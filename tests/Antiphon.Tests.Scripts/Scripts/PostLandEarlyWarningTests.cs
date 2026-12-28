using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Antiphon.Nightly;
using Antiphon.TestSupport;
using Antiphon.Tests.Infrastructure;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// CARD-1784 S1. The post-land early warning plans a Linux early-warning lane (antiphon-scripts post-land-early-warning,
/// Antiphon.Nightly.PostLandEarlyWarning), called in-process: the entry, the detached lane (started by an in-process
/// launcher, as the CLI's --child relaunch), the lock and the receipts. The impacted-classes selector stands in as a
/// reader of the fixture's table; the "real slot" cases start a compiled fake build slot (script-harness-host).
/// The seams are the CLI's POST_LAND_WARNING_* variables, read through PostLandSettings.FromEnvironment.
/// </summary>
[Category("Unit")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class PostLandEarlyWarningTests
{
    private const string ForbiddenLetterOr =
        "(A*)|(B*)|(C*)|(D*)|(E*)|(F*)|(G*)|(H*)|(I*)|(J*)|(K*)|(L*)";

    private const string TestingSentence =
        "The post-land warning runs the shard manifest one shard at a time through the build-slot gate, skips a docs-only batch, and is not a per-task Final and not a replacement for the Windows Full run.";

    private const string OrchestratorSentence =
        "A post-land summary with new reds gets one Debug per new class under the rc run-group repair loop, before the rc cut, and the Windows qualification is left running.";

    private const string CheckpointsNamespace = "Antiphon.Tests.Checkpoints";

    // A desktop culture is in force while the core runs: startedAt and the budget are read invariantly.
    private static readonly CultureInfo WarningCulture = CultureInfo.GetCultureInfo("en-GB");

    private static readonly Regex ClassLine = new(
        @"^public\s+(?:(?:sealed|static|partial|abstract)\s+)*class\s+([A-Za-z_][A-Za-z0-9_]*)\b",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex FileNamespace = new(
        @"^namespace\s+([A-Za-z0-9_.]+)\s*;",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex BlockNamespace = new(
        @"^namespace\s+([A-Za-z0-9_.]+)\s*\{",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex RawStringRun = new(
        "\"{3,}",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    [Test]
    [Arguments(3)]
    [Arguments(7)]
    [Arguments(10)]
    [Arguments(15)]
    public void A_passing_trx_from_a_failed_shard_is_incomplete(int exit)
    {
        var root = OwnedTempRoot.CreateOwned();
        try
        {
            var payload = new PostLandPayload { State = "run", TipSha = new string('a', 40), BaseSha = new string('b', 40),
                Shards = [new PostLandShard { Id = "one", Exit = exit }] };
            var folder = Directory.CreateDirectory(Path.Combine(root, payload.TipSha));
            File.WriteAllText(Path.Combine(folder.FullName, "one.trx"), Trx(("Ns.Tests", "Ok", "Passed")));

            PostLandEarlyWarning.CompleteOutcome(payload, root, root).ShouldBe(1);
            payload.SummaryLine.ShouldContain("new-reds=unknown");
        }
        finally { OwnedTempRoot.Release(root); }
    }

    [Test]
    public async Task Docs_only_range_skips()
    {
        using var fixture = Fixture.Create();
        fixture.WriteUnitClass("Antiphon.Tests.Fixture", "FixtureUnitTests");
        fixture.WriteTable("src/Fixture.cs", "FixtureUnitTests");

        var docs = await fixture.PlanAsync(fixture.Paths("docs/owner.md"));
        docs.Exit.ShouldBe(0, docs.Text);
        docs.State.ShouldBe("skipped-docs");
        docs.Shards.Count.ShouldBe(0);
        docs.Root.GetProperty("slot").GetBoolean().ShouldBeFalse();

        var outside = await fixture.PlanAsync(fixture.Paths("README.md"));
        outside.Exit.ShouldBe(0, outside.Text);
        outside.State.ShouldBe("run", outside.Text);
        outside.State.ShouldNotBe("skipped-docs");

        fixture.WriteFile(
            "tests/Antiphon.Tests/DocPin.cs",
            "namespace Antiphon.Tests.Fixture;\npublic sealed class DocPin\n{\n    public void Holds() { var path = \"docs/pinned-by-unit.md\"; }\n}\n");
        var pinned = await fixture.PlanAsync(fixture.Paths("docs/pinned-by-unit.md"));
        pinned.Exit.ShouldBe(0, pinned.Text);
        pinned.State.ShouldBe("run", pinned.Text);
        pinned.State.ShouldNotBe("skipped-docs");

        var empty = await fixture.PlanAsync(fixture.Paths());
        empty.Exit.ShouldBe(0, empty.Text);
        empty.State.ShouldBe("skipped-docs");

        var code = await fixture.PlanAsync(fixture.Paths("src/Widget.cs"));
        code.Exit.ShouldBe(0, code.Text);
        code.State.ShouldBe("run", code.Text);
        code.State.ShouldNotBe("skipped-docs");
    }

    [Test]
    public async Task Code_range_plans_namespace_shards_and_one_lane()
    {
        using var fixture = Fixture.Create();
        fixture.WriteUnitClass("Antiphon.Tests.Alpha", "AlphaTests");
        fixture.WriteUnitClass("Antiphon.Tests.Beta", "BetaTests");
        fixture.WriteTable("src/Fixture.cs", "AlphaTests");

        var open = await fixture.PlanAsync(fixture.Paths("src/Widget.cs"));
        open.Exit.ShouldBe(0, open.Text);
        open.State.ShouldBe("run", open.Text);
        open.Root.GetProperty("lane").GetInt32().ShouldBe(1);
        var filters = open.Shards.Select(shard => shard.GetProperty("filter").GetString()).ToArray();
        filters.ShouldBe(new[]
        {
            "/*/Antiphon.Tests.Alpha/*/*[Category=Unit]",
            "/*/Antiphon.Tests.Beta/*/*[Category=Unit]",
        });
        open.Shards.ShouldAllBe(shard => shard.GetProperty("kind").GetString() == "unit");

        // A live owner (this test process, with no run id of the plan's) holds the lock.
        fixture.WriteLock(Environment.ProcessId);
        var busy = await fixture.PlanAsync(fixture.Paths("src/Widget.cs"));
        busy.Exit.ShouldBe(0, busy.Text);
        busy.State.ShouldBe("skipped-busy", busy.Text);
        busy.Shards.Count.ShouldBe(0, busy.Text);
        busy.Root.GetProperty("lane").GetInt32().ShouldBe(1);
    }

    [Test]
    public async Task Start_inside_sixty_minutes_is_hourly()
    {
        using var fixture = Fixture.Create();
        fixture.WriteUnitClass("Antiphon.Tests.Fixture", "FixtureUnitTests");
        fixture.WriteTable("src/Fixture.cs", "FixtureUnitTests");
        fixture.WriteLastStart(DateTime.UtcNow.AddMinutes(-30));

        var inside = await fixture.PlanAsync(fixture.Paths("src/Widget.cs"));
        inside.Exit.ShouldBe(0, inside.Text);
        inside.State.ShouldBe("skipped-hourly", inside.Text);
        inside.Shards.Count.ShouldBe(0);

        fixture.WriteLastStart(DateTime.UtcNow.AddMinutes(-61));
        var outside = await fixture.PlanAsync(fixture.Paths("src/Widget.cs"));
        outside.Exit.ShouldBe(0, outside.Text);
        outside.State.ShouldBe("run", outside.Text);
    }

    [Test]
    public async Task New_reds_are_failures_absent_from_the_ancestor_receipt()
    {
        using var repo = GitRepo.Create();
        repo.WriteUnitClass("Antiphon.Tests.Fixture", "FixtureUnitTests");
        repo.WriteTable("src/Code.cs", "FixtureUnitTests");
        var older = repo.Commit("older", "2026-11-01T00:00:00Z");
        repo.WriteFile("notes/nearer.txt", "nearer\n");
        var nearer = repo.Commit("nearer", "2026-11-02T00:00:00Z");
        repo.WriteFile("src/Code.cs", "class Code { }\n");
        var tip = repo.Commit("tip", "2026-11-03T00:00:00Z");
        var shard = "unit-ns-Antiphon.Tests.Fixture";
        repo.WriteTrx(tip, shard, Trx(
            ("Synthetic.Ancient", "Fail", "Failed"),
            ("Synthetic.Mid", "Fail", "Failed"),
            ("Synthetic.Fresh", "Fail", "Failed"),
            ("Synthetic.Mid", "Ok", "Passed")));
        repo.WriteReceipt(older, "completed", "Ancient.Fail", "Mid.Fail");
        repo.WriteReceipt(nearer, "completed", "Mid.Fail");
        repo.WriteReceipt(new string('a', 40), "completed", "Fresh.Fail");

        var compared = await repo.PlanRangeAsync(older + ".." + tip);
        compared.Exit.ShouldBe(1, compared.Text);
        Names(compared.Root, "newReds").ShouldBe(new[] { "Ancient.Fail", "Fresh.Fail" });
        compared.Root.GetProperty("previousTipSha").GetString().ShouldBe(nearer);

        using var first = GitRepo.Create();
        first.WriteUnitClass("Antiphon.Tests.Fixture", "FixtureUnitTests");
        first.WriteTable("src/Code.cs", "FixtureUnitTests");
        first.WriteFile("src/Code.cs", "class Code { }\n");
        var only = first.Commit("only", "2026-11-03T00:00:00Z");
        var parent = new string('b', 40);
        first.WriteTrx(only, shard, Trx(
            ("Synthetic.Ancient", "Fail", "Failed"),
            ("Synthetic.Fresh", "Fail", "Failed")));
        var opened = await first.PlanAsync(first.Paths("src/Code.cs"), parent + ".." + only);
        opened.Exit.ShouldBe(1, opened.Text);
        Names(opened.Root, "newReds").ShouldBe(new[] { "Ancient.Fail", "Fresh.Fail" });
        opened.Root.GetProperty("previousTipSha").ValueKind.ShouldBe(JsonValueKind.Null);
    }

    [Test]
    public async Task Summary_line_names_tip_batch_and_new_reds()
    {
        const string baseline = "1111111111111111111111111111111111111111";
        const string tip = "2222222222222222222222222222222222222222";
        using var fixture = Fixture.Create();
        fixture.WriteUnitClass("Antiphon.Tests.Fixture", "FixtureUnitTests");
        fixture.WriteTable("src/Fixture.cs", "FixtureUnitTests");
        fixture.WriteTrx(tip, "unit-ns-Antiphon.Tests.Fixture", Trx(
            ("Antiphon.Tests.Fixture.FixtureUnitTests", "Breaks", "Failed")));

        var plan = await fixture.PlanAsync(fixture.Paths("src/Widget.cs"), baseline + ".." + tip);
        plan.Exit.ShouldBe(1, plan.Text);
        var line = plan.Root.GetProperty("summaryLine").GetString();
        line.ShouldBe(
            "post-land tip=2222222222222222222222222222222222222222 batch=111111111111..222222222222 new-reds=1 FixtureUnitTests.Breaks owed-windows=0");
    }

    [Test]
    public async Task Non_linux_run_refuses_before_a_slot()
    {
        using var blocked = GitRepo.Create();
        blocked.WriteUnitClass("Antiphon.Tests.Fixture", "FixtureUnitTests");
        blocked.WriteTable("src/Code.cs", "FixtureUnitTests");
        blocked.WriteFile("src/Code.cs", "class Code { }\n");
        var tip = blocked.Commit("tip", "2026-11-04T00:00:00Z");
        var shim = Path.Combine(blocked.ReceiptRoot, "slot-shim.txt");
        var runnable = blocked.Paths("src/Code.cs");

        var linuxHost = OperatingSystem.IsLinux();
        var absent = await blocked.RunAsync(plan: false, range: new string('0', 40) + ".." + new string('0', 40), fileList: runnable,
            env: new Dictionary<string, string> { ["POST_LAND_WARNING_SLOT_SHIM"] = shim });
        if (linuxHost)
        {
            absent.Exit.ShouldBe(2, absent.Text);
            absent.Text.ShouldContain("refused=head-mismatch", Case.Sensitive);
            absent.Text.ShouldNotContain("refused=not-linux", Case.Sensitive);
        }
        else
        {
            absent.Exit.ShouldBe(3, absent.Text);
            absent.Text.ShouldContain("refused=not-linux", Case.Sensitive);
            absent.Text.ShouldContain("run this lane on the Linux host", Case.Sensitive);
        }

        File.Exists(shim).ShouldBeFalse();

        var empty = await blocked.RunAsync(plan: false, range: new string('0', 40) + ".." + new string('0', 40), fileList: runnable,
            env: new Dictionary<string, string> { ["POST_LAND_WARNING_PLATFORM"] = "", ["POST_LAND_WARNING_SLOT_SHIM"] = shim });
        if (linuxHost)
        {
            empty.Exit.ShouldBe(2, empty.Text);
            empty.Text.ShouldContain("refused=head-mismatch", Case.Sensitive);
            empty.Text.ShouldNotContain("refused=not-linux", Case.Sensitive);
        }
        else
        {
            empty.Exit.ShouldBe(3, empty.Text);
            empty.Text.ShouldContain("refused=not-linux", Case.Sensitive);
            empty.Text.ShouldContain("run this lane on the Linux host", Case.Sensitive);
        }

        File.Exists(shim).ShouldBeFalse();

        var windows = await blocked.RunAsync(plan: false, range: new string('c', 40) + ".." + tip, fileList: runnable,
            env: new Dictionary<string, string> { ["POST_LAND_WARNING_PLATFORM"] = "windows", ["POST_LAND_WARNING_SLOT_SHIM"] = shim });
        windows.Exit.ShouldBe(3, windows.Text);
        windows.Text.ShouldContain("refused=not-linux", Case.Sensitive);
        windows.Text.ShouldContain("run this lane on the Linux host", Case.Sensitive);
        File.Exists(shim).ShouldBeFalse();
        File.Exists(Path.Combine(blocked.ReceiptRoot, tip + ".json")).ShouldBeFalse();
        blocked.LaneCount.ShouldBe(0);
    }

    [Test]
    public async Task Manifest_uses_no_letter_or_and_partitions_unit_classes()
    {
        var root = DockerStackDocuments.RepoRoot;
        var manifestPath = Path.Combine(root, "tests", "post-land-unit-shards.json");
        var manifest = await File.ReadAllTextAsync(manifestPath);
        manifest.ShouldNotContain(ForbiddenLetterOr);
        manifest.ShouldContain("/*/<namespace>/*/*[Category=Unit]", Case.Sensitive);
        manifest.ShouldContain("/*/Antiphon.Tests.Checkpoints/<Letter>*/*[Category=Unit]", Case.Sensitive);

        using var list = new Fixture(root, Path.Combine(Path.GetTempPath(), "post-land-manifest-" + Guid.NewGuid().ToString("N")), deleteRepo: false);
        var plan = await list.PlanAsync(list.Paths("src/post-land-early-warning-unmatched.cs"));
        plan.Exit.ShouldBe(0, plan.Text);
        plan.State.ShouldBe("run", plan.Text);
        var census = Census(root);
        census.Any(row => row.Namespace == CheckpointsNamespace).ShouldBeTrue("this tree has Checkpoints unit classes");
        var seen = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var shard in plan.Shards.Where(shard => shard.GetProperty("kind").GetString() == "unit"))
        {
            var filter = shard.GetProperty("filter").GetString() ?? "";
            filter.ShouldNotContain(ForbiddenLetterOr);
            foreach (var item in shard.GetProperty("classes").EnumerateArray())
            {
                var name = item.GetProperty("name").GetString() ?? "";
                var ns = item.GetProperty("namespace").GetString() ?? "";
                var key = ns + "\n" + name;
                seen.ContainsKey(key).ShouldBeFalse(key);
                if (ns == CheckpointsNamespace)
                    filter.ShouldBe("/*/" + "Antiphon.Tests.Checkpoints/" + name.Substring(0, 1) + "*/*[Category=Unit]");
                else
                    filter.ShouldBe("/*/" + ns + "/*/*[Category=Unit]");
                seen.Add(key, filter);
            }
        }

        var expected = census.Select(row => row.Namespace + "\n" + row.Name).ToHashSet(StringComparer.Ordinal);
        var actualKeys = seen.Keys.OrderBy(key => key, StringComparer.Ordinal).ToArray();
        var expectedKeys = expected.OrderBy(key => key, StringComparer.Ordinal).ToArray();
        actualKeys.ShouldBe(expectedKeys);
        var ids = plan.Shards.Select(shard => shard.GetProperty("id").GetString() ?? "").ToArray();
        ids.Distinct(StringComparer.Ordinal).Count().ShouldBe(ids.Length);
        plan.Text.ShouldNotContain(ForbiddenLetterOr);
    }

    [Test]
    public async Task Classes_inside_raw_string_fixtures_plan_no_shard()
    {
        using var fixture = Fixture.Create();
        fixture.WriteUnitClass("Antiphon.Tests.Alpha", "AlphaTests");
        fixture.WriteTable("src/Fixture.cs", "AlphaTests");
        fixture.WriteFile(
            "tests/Antiphon.Tests/FixtureTextTests.cs",
            "namespace Antiphon.Tests.Alpha;\n\n[Category(\"Unit\")]\npublic sealed class FixtureTextTests\n{\n    [Test]\n    public void Holds()\n    {\n"
            + "        var partial = \"\"\"\n            namespace Phantom;\n            public partial class GhostTests\n            {\n                [Test]\n                public void One() { }\n            }\n            \"\"\";\n"
            + "        var unit = \"\"\"\n            [Category(\"Unit\")]\n            public sealed class GhostTests\n            {\n                [Test]\n                public void Two() { }\n            }\n            \"\"\";\n"
            + "        var inline = \"\"\"public sealed class InlineTests { }\"\"\";\n"
            + "    }\n}\n\n[Category(\"Unit\")]\npublic sealed class AfterTextTests\n{\n    [Test]\n    public void Holds() { }\n}\n");

        var plan = await fixture.PlanAsync(fixture.Paths("src/Widget.cs"));
        plan.Exit.ShouldBe(0, plan.Text);
        plan.State.ShouldBe("run", plan.Text);
        var filters = plan.Shards.Select(shard => shard.GetProperty("filter").GetString()).ToArray();
        filters.ShouldBe(new[] { "/*/Antiphon.Tests.Alpha/*/*[Category=Unit]" }, plan.Text);
        var names = plan.Shards.SelectMany(shard => shard.GetProperty("classes").EnumerateArray().Select(item => item.GetProperty("name").GetString() ?? ""))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        names.ShouldBe(new[] { "AfterTextTests", "AlphaTests", "FixtureTextTests" }, plan.Text);
        Census(fixture.Repo).Select(row => row.Namespace + "." + row.Name).OrderBy(name => name, StringComparer.Ordinal)
            .ShouldBe(new[] { "Antiphon.Tests.Alpha.AfterTextTests", "Antiphon.Tests.Alpha.AlphaTests", "Antiphon.Tests.Alpha.FixtureTextTests" });
    }

    // rc run e4e44164 (group 127): a partial class whose first-walked declaration carries no Category attribute
    // (QualificationTimingTests.Runs.cs, RefreshGithubTokenScriptTests.RemoteCommand.cs, ReleaseImpactEnvelopeTests.P2*.cs)
    // still takes its [Category("Unit")] from another declaration, as the compiler merges partial attributes.
    [Test]
    public async Task Partial_class_takes_its_unit_category_from_any_declaration()
    {
        using var fixture = Fixture.Create();
        fixture.WriteUnitClass("Antiphon.Tests.Alpha", "AlphaTests");
        fixture.WriteTable("src/Fixture.cs", "AlphaTests");
        fixture.WriteFile(
            "tests/Antiphon.Tests/SplitTests.cs",
            "namespace Antiphon.Tests.Beta;\n\npublic sealed partial class SplitTests\n{\n    [Test]\n    public void First() { }\n}\n\n"
            + "[Category(\"Unit\")]\npublic sealed partial class SplitTests\n{\n    [Test]\n    public void Second() { }\n}\n");

        var plan = await fixture.PlanAsync(fixture.Paths("src/Widget.cs"));
        plan.Exit.ShouldBe(0, plan.Text);
        plan.State.ShouldBe("run", plan.Text);
        var names = plan.Shards.Where(shard => shard.GetProperty("kind").GetString() == "unit")
            .SelectMany(shard => shard.GetProperty("classes").EnumerateArray().Select(item => item.GetProperty("namespace").GetString() + "." + item.GetProperty("name").GetString()))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        names.ShouldBe(new[] { "Antiphon.Tests.Alpha.AlphaTests", "Antiphon.Tests.Beta.SplitTests" }, plan.Text);
    }

    [Test]
    public async Task Integration_list_drops_unit_classes_and_records_windows_as_owed()
    {
        using var fixture = Fixture.Create();
        fixture.WriteUnitClass("Antiphon.Tests.Fixture", "UnitSideTests");
        for (var i = 1; i <= 9; i++)
            fixture.WriteIntegrationClass("Antiphon.Tests.Fixture", "Int" + i.ToString("00") + "Tests");
        fixture.WriteIntegrationClass("Antiphon.Tests.Fixture", "WinOnlyTests");
        var classes = new List<string> { "UnitSideTests", "WinOnlyTests" };
        for (var i = 1; i <= 9; i++)
            classes.Add("Int" + i.ToString("00") + "Tests");
        fixture.WriteWindowsTable("src/Mixed.cs", classes, "WinOnlyTests");

        var plan = await fixture.PlanAsync(fixture.Paths("src/Mixed.cs"));
        plan.Exit.ShouldBe(0, plan.Text);
        plan.State.ShouldBe("run", plan.Text);
        var integration = plan.Shards.Where(shard => shard.GetProperty("kind").GetString() == "integration").ToArray();
        integration.Length.ShouldBe(2);
        var names = integration.SelectMany(shard => shard.GetProperty("classes").EnumerateArray().Select(item => item.GetProperty("name").GetString() ?? "")).ToArray();
        names.Length.ShouldBe(9);
        names.ShouldNotContain("UnitSideTests");
        names.ShouldNotContain("WinOnlyTests");
        integration[0].GetProperty("classes").GetArrayLength().ShouldBe(8);
        integration[1].GetProperty("classes").GetArrayLength().ShouldBe(1);
        var owed = plan.Root.GetProperty("owedWindows").EnumerateArray().ToArray();
        owed.Length.ShouldBe(1);
        owed[0].GetProperty("passed").GetBoolean().ShouldBeFalse();
        (owed[0].GetProperty("filter").GetString() ?? "").ShouldContain("WinOnlyTests", Case.Sensitive);
        plan.Root.GetProperty("summaryLine").GetString().ShouldContain("owed-windows=1", Case.Sensitive);
    }

    [Test]
    [Timeout(60_000)]
    public async Task Build_exit_skips_shards_and_writes_an_incomplete_receipt()
    {
        using var repo = GitRepo.Create();
        var tip = repo.CommitCodeTip();
        var shim = Path.Combine(repo.ReceiptRoot, "slot-shim.txt");
        var parent = repo.CommitParent(tip);
        var run = await repo.RunDetachedAsync(parent + ".." + tip, repo.Paths("src/Code.cs"), new Dictionary<string, string>
        {
            ["POST_LAND_WARNING_PLATFORM"] = "linux",
            ["POST_LAND_WARNING_SLOT_SHIM"] = shim,
            ["POST_LAND_WARNING_SLOT_BUILD_EXIT"] = "4",
        });
        run.Exit.ShouldBe(0, run.Text);
        var receipt = await repo.WaitReceiptAsync(tip, TimeSpan.FromSeconds(20));
        receipt.RootElement.GetProperty("state").GetString().ShouldBe("incomplete");
        receipt.RootElement.GetProperty("buildExit").GetInt32().ShouldBe(4);
        (receipt.RootElement.GetProperty("summaryLine").GetString() ?? "").ShouldContain("new-reds=unknown build=4", Case.Sensitive);
        var shimText = await File.ReadAllTextAsync(shim);
        CountOf(shimText, "dotnet build").ShouldBe(1);
        shimText.ShouldNotContain("--no-build", Case.Sensitive);

        repo.WriteFile("src/Code.cs", "class Code2 { }\n");
        var next = repo.Commit("next", "2026-11-05T00:00:00Z");
        var follow = await repo.PlanAsync(repo.Paths("src/Code.cs"), tip + ".." + next, force: true);
        follow.Exit.ShouldBe(0, follow.Text);
        follow.Root.GetProperty("previousTipSha").ValueKind.ShouldBe(JsonValueKind.Null);
    }

    [Test]
    [Timeout(60_000)]
    public async Task Shard_error_timeout_and_aborted_are_failures()
    {
        using var repo = GitRepo.Create();
        var tip = repo.CommitCodeTip();
        var trxPath = Path.Combine(repo.ReceiptRoot, "fresh-outcomes.trx");
        await File.WriteAllTextAsync(trxPath, Trx(
            ("Synthetic.Ancient", "Boom", "Error"),
            ("Synthetic.Ancient", "Hung", "Timeout"),
            ("Synthetic.Ancient", "Stopped", "Aborted"),
            ("Synthetic.Ancient", "Ok", "Passed")));
        var shim = Path.Combine(repo.ReceiptRoot, "slot-shim.txt");
        var parent = repo.CommitParent(tip);
        var run = await repo.RunDetachedAsync(parent + ".." + tip, repo.Paths("src/Code.cs"), new Dictionary<string, string>
        {
            ["POST_LAND_WARNING_PLATFORM"] = "linux",
            ["POST_LAND_WARNING_SLOT_SHIM"] = shim,
            ["POST_LAND_WARNING_SLOT_SHARD_EXIT"] = "2",
            ["POST_LAND_WARNING_SLOT_TRX"] = trxPath,
        });
        run.Exit.ShouldBe(0, run.Text);
        var receipt = await repo.WaitReceiptAsync(tip, TimeSpan.FromSeconds(20));
        receipt.RootElement.GetProperty("state").GetString().ShouldBe("completed");
        var names = receipt.RootElement.GetProperty("newReds").EnumerateArray().Select(item => item.GetString() ?? "").ToArray();
        names.ShouldBe(new[] { "Ancient.Boom", "Ancient.Hung", "Ancient.Stopped" });
        var shards = receipt.RootElement.GetProperty("shards").EnumerateArray().ToArray();
        shards.ShouldAllBe(shard => shard.GetProperty("exit").GetInt32() == 2);
    }

    [Test]
    [Timeout(60_000)]
    public async Task Stale_trx_and_nonzero_shard_exit_are_not_a_green()
    {
        using var repo = GitRepo.Create();
        var tip = repo.CommitCodeTip();
        var shard = "unit-ns-Antiphon.Tests.Fixture";
        repo.WriteTrx(tip, shard, Trx(("Synthetic.Stale", "Old", "Failed")));
        var shim = Path.Combine(repo.ReceiptRoot, "slot-shim.txt");
        var parent = repo.CommitParent(tip);
        var run = await repo.RunDetachedAsync(parent + ".." + tip, repo.Paths("src/Code.cs"), new Dictionary<string, string>
        {
            ["POST_LAND_WARNING_PLATFORM"] = "linux",
            ["POST_LAND_WARNING_SLOT_SHIM"] = shim,
            ["POST_LAND_WARNING_SLOT_SHARD_EXIT"] = "2",
        });
        run.Exit.ShouldBe(0, run.Text);
        var receipt = await repo.WaitReceiptAsync(tip, TimeSpan.FromSeconds(20));
        receipt.RootElement.GetProperty("state").GetString().ShouldBe("incomplete");
        var line = receipt.RootElement.GetProperty("summaryLine").GetString() ?? "";
        line.ShouldContain("new-reds=unknown", Case.Sensitive);
        line.ShouldContain("no-trx=" + shard, Case.Sensitive);
        line.ShouldNotContain("Stale.Old", Case.Sensitive);
        var names = receipt.RootElement.GetProperty("newReds").EnumerateArray().Select(item => item.GetString() ?? "").ToArray();
        names.ShouldBe(Array.Empty<string>());
    }

    [Test]
    [Timeout(60_000)]
    public async Task Slow_shard_is_recorded_on_the_receipt()
    {
        using var repo = GitRepo.Create();
        var tip = repo.CommitCodeTip();
        var trxPath = Path.Combine(repo.ReceiptRoot, "slow-green.trx");
        await File.WriteAllTextAsync(trxPath, Trx(("Synthetic.Ancient", "Ok", "Passed")));
        var shim = Path.Combine(repo.ReceiptRoot, "slot-shim.txt");
        var parent = repo.CommitParent(tip);
        var run = await repo.RunDetachedAsync(parent + ".." + tip, repo.Paths("src/Code.cs"), new Dictionary<string, string>
        {
            ["POST_LAND_WARNING_PLATFORM"] = "linux",
            ["POST_LAND_WARNING_SLOT_SHIM"] = shim,
            ["POST_LAND_WARNING_SLOT_TRX"] = trxPath,
            ["POST_LAND_WARNING_SLOT_DELAY_MS"] = "50",
            ["POST_LAND_WARNING_SHARD_BUDGET_MINUTES"] = "0",
        });
        run.Exit.ShouldBe(0, run.Text);
        var receipt = await repo.WaitReceiptAsync(tip, TimeSpan.FromSeconds(20));
        var slow = receipt.RootElement.GetProperty("slowShards").EnumerateArray().Select(item => item.GetString() ?? "").ToArray();
        slow.ShouldContain("unit-ns-Antiphon.Tests.Fixture");
        var shard = receipt.RootElement.GetProperty("shards").EnumerateArray()
            .Single(item => item.GetProperty("id").GetString() == "unit-ns-Antiphon.Tests.Fixture");
        shard.GetProperty("slow").GetBoolean().ShouldBeTrue();
    }

    [Test]
    [Timeout(90_000)]
    public async Task Second_run_refuses_while_the_lane_holds_the_lock()
    {
        using var repo = GitRepo.Create();
        var tip = repo.CommitCodeTip();
        var shim = Path.Combine(repo.ReceiptRoot, "slot-shim.txt");
        var parent = repo.CommitParent(tip);
        var range = parent + ".." + tip;
        var list = repo.Paths("src/Code.cs");
        var env = new Dictionary<string, string>
        {
            ["POST_LAND_WARNING_PLATFORM"] = "linux",
            ["POST_LAND_WARNING_SLOT_SHIM"] = shim,
        };

        var selectorEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // The detached lane reaches the selector after taking lock.json, and keeps that lock
        // until the test has received the second lane's marker. This is a live-owner check.
        // It does not witness two publishers of an absent lock.json.
        // Two_processes_publish_exactly_one_owner is that witness.
        var first = repo.RunAsync(plan: false, range: range, fileList: list, env: env, selector: request =>
        {
            selectorEntered.SetResult();
            releaseFirst.Task.GetAwaiter().GetResult();
            return TableSelector(request);
        });

        try
        {
            var started = await first;
            started.Exit.ShouldBe(0, started.Text);
            started.State.ShouldBe("started", started.Text);
            await selectorEntered.Task.WaitAsync(TimeSpan.FromSeconds(20));

            var second = await repo.RunAsync(plan: false, range: range, fileList: list, env: env);
            second.Exit.ShouldBe(0, second.Text);
            second.State.ShouldBe("skipped-busy", second.Text);
        }
        finally
        {
            releaseFirst.TrySetResult();
            await repo.WaitLanesAsync(TimeSpan.FromSeconds(20));
        }

        File.Exists(Path.Combine(repo.ReceiptRoot, "lock.json")).ShouldBeFalse();
        var shimText = await File.ReadAllTextAsync(shim);
        CountOf(shimText, "dotnet build").ShouldBe(1);
    }

    // One committed trial count. Each trial is two OS processes calling production EnterLock
    // on one absent lock.json. The 1,000-trial probes were one-off and are not this test.
    private const int PublicationTrials = 24;

    [Test]
    [Timeout(60_000)]
    public async Task Two_processes_publish_exactly_one_owner()
    {
        File.Exists(SlotHelper).ShouldBeTrue(SlotHelper);
        var failures = new List<string>();
        var watch = Stopwatch.StartNew();
        for (var trial = 1; trial <= PublicationTrials; trial++)
        {
            var (wins, detail) = await PublicationTrialAsync();
            if (wins != 1)
                failures.Add(trial.ToString(CultureInfo.InvariantCulture) + " wins=" + wins + " " + detail);
        }

        watch.Stop();
        var elapsed = watch.Elapsed.TotalMilliseconds.ToString("0", CultureInfo.InvariantCulture);
        Console.WriteLine(
            "post-land-lock trials=" + PublicationTrials.ToString(CultureInfo.InvariantCulture)
            + " failures=" + failures.Count.ToString(CultureInfo.InvariantCulture)
            + " elapsedMs=" + elapsed);
        failures.ShouldBeEmpty("elapsedMs=" + elapsed);
    }

    // File.ReadAllTextAsync uses FileShare.Read. An exclusive holder denies that open on Linux and
    // Windows. A writer that only shares read (the share File.WriteAllText uses) denies it on
    // Windows and does not on Linux, where every share other than None is one shared lock.
    [Test]
    [Timeout(30_000)]
    public async Task Result_read_rejects_an_exclusive_holder_and_shares_a_writer()
    {
        var root = Directory.CreateTempSubdirectory("post-land-lock-read-").FullName;
        var path = Path.Combine(root, "right.result");
        try
        {
            await File.WriteAllTextAsync(path, "true\n");
            await using (var held = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var denied = await Should.ThrowAsync<IOException>(() => File.ReadAllTextAsync(path));
                denied.Message.ShouldContain("being used by another process");
            }

            (await ReadChildResultAsync(path)).Trim().ShouldBe("true");
            if (!OperatingSystem.IsWindows())
                return;

            await using var writer = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read);
            var windowsDenied = await Should.ThrowAsync<IOException>(() => File.ReadAllTextAsync(path));
            windowsDenied.Message.ShouldContain("being used by another process");
            (await ReadChildResultAsync(path)).Trim().ShouldBe("true");
        }
        finally
        {
            try { ReadOnlyDirectory.Delete(root); }
            catch (IOException) { }
        }
    }

    private static async Task<string> ReadChildResultAsync(string path)
    {
        await using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync();
    }

    private static async Task<(int Wins, string Detail)> PublicationTrialAsync()
    {
        var root = Directory.CreateTempSubdirectory("post-land-lock-").FullName;
        var lockPath = Path.Combine(root, "lock.json");
        var goPath = Path.Combine(root, "go");
        var leftReady = Path.Combine(root, "left.ready");
        var rightReady = Path.Combine(root, "right.ready");
        var leftArmed = Path.Combine(root, "left.armed");
        var rightArmed = Path.Combine(root, "right.armed");
        var leftResult = Path.Combine(root, "left.result");
        var rightResult = Path.Combine(root, "right.result");
        var releasePath = Path.Combine(root, "release");
        using var left = StartLockProcess(lockPath, Guid.NewGuid().ToString("N"), leftReady, goPath, leftArmed, rightArmed, leftResult, releasePath);
        using var right = StartLockProcess(lockPath, Guid.NewGuid().ToString("N"), rightReady, goPath, rightArmed, leftArmed, rightResult, releasePath);
        var leftOut = left.StandardOutput.ReadToEndAsync();
        var leftErr = left.StandardError.ReadToEndAsync();
        var rightOut = right.StandardOutput.ReadToEndAsync();
        var rightErr = right.StandardError.ReadToEndAsync();
        try
        {
            if (!await WaitForFilesAsync(left, right, leftReady, rightReady, TimeSpan.FromSeconds(20)))
                return (0, "ready timeout " + await DrainAsync(left, right, leftOut, leftErr, rightOut, rightErr));

            File.WriteAllText(goPath, "go\n");
            if (!await WaitForFilesAsync(left, right, leftResult, rightResult, TimeSpan.FromSeconds(20)))
                return (0, "result timeout " + await DrainAsync(left, right, leftOut, leftErr, rightOut, rightErr));

            // Both result files exist while both processes are still running, so both EnterLock
            // calls have returned and the loser already saw the winner's live pid. Release them
            // and read only after they exit. File.ReadAllTextAsync opens with FileShare.Read,
            // which Windows rejects while another handle still has write or delete access.
            File.WriteAllText(releasePath, "release\n");
            await Task.WhenAll(left.WaitForExitAsync(), right.WaitForExitAsync()).WaitAsync(TimeSpan.FromSeconds(20));
            var leftWon = (await ReadChildResultAsync(leftResult)).Trim() == "true";
            var rightWon = (await ReadChildResultAsync(rightResult)).Trim() == "true";
            var wins = (leftWon ? 1 : 0) + (rightWon ? 1 : 0);
            var detail = "left=" + (leftWon ? "true" : "false") + " right=" + (rightWon ? "true" : "false")
                + " " + await ChildTextAsync(left, leftOut, leftErr)
                + " | " + await ChildTextAsync(right, rightOut, rightErr);
            return (wins, detail);
        }
        finally
        {
            if (!File.Exists(releasePath))
            {
                try { File.WriteAllText(releasePath, "release\n"); }
                catch (IOException) { }
            }
            StopProcess(left);
            StopProcess(right);
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }

    private static async Task<bool> WaitForFilesAsync(Process left, Process right, string leftPath, string rightPath, TimeSpan budget)
    {
        var ready = DateTime.UtcNow + budget;
        while (DateTime.UtcNow < ready)
        {
            if (left.HasExited || right.HasExited)
                return false;
            if (File.Exists(leftPath) && File.Exists(rightPath))
                return true;
            await Task.Delay(5);
        }

        return File.Exists(leftPath) && File.Exists(rightPath) && !left.HasExited && !right.HasExited;
    }

    private static Process StartLockProcess(
        string lockPath, string runId, string readyPath, string goPath, string ownArmed, string peerArmed, string resultPath, string releasePath)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var arg in new[] { SlotHelper, "post-land-lock", lockPath, runId, readyPath, goPath, ownArmed, peerArmed, resultPath, releasePath })
            start.ArgumentList.Add(arg);
        return Process.Start(start) ?? throw new InvalidOperationException("post-land lock helper did not start");
    }

    private static async Task<string> DrainAsync(
        Process left, Process right, Task<string> leftOut, Task<string> leftErr, Task<string> rightOut, Task<string> rightErr)
    {
        StopProcess(left);
        StopProcess(right);
        return await ChildTextAsync(left, leftOut, leftErr) + " | " + await ChildTextAsync(right, rightOut, rightErr);
    }

    private static async Task<string> ChildTextAsync(Process process, Task<string> stdout, Task<string> stderr)
    {
        var outText = await stdout;
        var errText = await stderr;
        var exit = process.HasExited ? process.ExitCode.ToString(CultureInfo.InvariantCulture) : "running";
        return "exit=" + exit
            + " out=" + outText.Trim()
            + (errText.Length == 0 ? "" : " err=" + errText.Trim());
    }

    private static void StopProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            process.WaitForExit(5_000);
        }
        catch (InvalidOperationException) { }
    }

    [Test]
    [Timeout(60_000)]
    public async Task Real_slot_exit_zero_runs_shards_and_completes()
    {
        // POST_LAND_WARNING_SLOT_SCRIPT takes a non-.ps1 fake: a .dll runs under dotnet, any other path directly.
        var helper = SlotHelper;
        PostLandSettings.FromEnvironment(name => name == "POST_LAND_WARNING_SLOT_SCRIPT" ? helper : null, DockerStackDocuments.RepoRoot)
            .SlotCommand.ShouldBe(new[] { "dotnet", helper });
        PostLandSettings.SlotCommandFor("/opt/fake-slot").ShouldBe(new[] { "/opt/fake-slot" });

        var ran = await RunRealSlotAsync(buildExit: 0, shardExit: 0, trxBody: Trx(("Synthetic.Ancient", "Ok", "Passed")));
        ran.Receipt.RootElement.GetProperty("state").GetString().ShouldBe("completed");
        ran.Receipt.RootElement.GetProperty("buildExit").GetInt32().ShouldBe(0);
        var shard = ran.Receipt.RootElement.GetProperty("shards").EnumerateArray().Single();
        shard.GetProperty("exit").GetInt32().ShouldBe(0);
        ran.Marker.ShouldContain("--no-build", Case.Sensitive);
        (ran.Receipt.RootElement.GetProperty("summaryLine").GetString() ?? "").ShouldNotContain("build=4", Case.Sensitive);
        ran.SlotLog.ShouldContain("BUILD SLOT granted", Case.Sensitive);
    }

    [Test]
    [Timeout(60_000)]
    public async Task Real_slot_exit_four_is_incomplete_and_skips_shards()
    {
        var ran = await RunRealSlotAsync(buildExit: 4, shardExit: 0, trxBody: Trx(("Synthetic.Ancient", "Ok", "Passed")));
        ran.Receipt.RootElement.GetProperty("state").GetString().ShouldBe("incomplete");
        ran.Receipt.RootElement.GetProperty("buildExit").GetInt32().ShouldBe(4);
        (ran.Receipt.RootElement.GetProperty("summaryLine").GetString() ?? "").ShouldContain("new-reds=unknown build=4", Case.Sensitive);
        ran.Marker.ShouldNotContain("--no-build", Case.Sensitive);
    }

    [Test]
    [Timeout(60_000)]
    public async Task Real_slot_shard_exit_records_an_int_and_the_failures()
    {
        var ran = await RunRealSlotAsync(buildExit: 0, shardExit: 2, trxBody: Trx(("Synthetic.Ancient", "Boom", "Failed")));
        ran.Receipt.RootElement.GetProperty("state").GetString().ShouldBe("completed");
        var shard = ran.Receipt.RootElement.GetProperty("shards").EnumerateArray().Single();
        shard.GetProperty("exit").GetInt32().ShouldBe(2);
        Names(ran.Receipt.RootElement, "newReds").ShouldBe(new[] { "Ancient.Boom" });
        ran.Marker.ShouldContain("--no-build", Case.Sensitive);
    }

    [Test]
    [Timeout(30_000)]
    public async Task Stale_lock_reclaim_is_exclusive()
    {
        using var fixture = Fixture.Create();
        fixture.WriteLockAt(DeadPid(), DateTime.UtcNow.AddHours(-1));
        var lockPath = Path.Combine(fixture.ReceiptRoot, "lock.json");
        const string leftRunId = "cccccccccccccccccccccccccccccccc";
        const string rightRunId = "dddddddddddddddddddddddddddddddd";
        // Two reclaimers of one stale lock, the second renaming it aside after the first has re-taken it.
        var left = Task.Run(() => PostLandEarlyWarning.EnterLock(lockPath, leftRunId, reclaimDelayMs: 200));
        var right = Task.Run(() => PostLandEarlyWarning.EnterLock(lockPath, rightRunId, reclaimDelayMs: 800));
        var acquired = await Task.WhenAll(left, right).WaitAsync(TimeSpan.FromSeconds(20));
        acquired.Count(won => won).ShouldBe(1, "left=" + acquired[0] + " right=" + acquired[1]);
        var winner = acquired[0] ? leftRunId : rightRunId;
        var held = JsonDocument.Parse(await File.ReadAllTextAsync(lockPath));
        held.RootElement.GetProperty("pid").GetInt32().ShouldBe(Environment.ProcessId);
        held.RootElement.GetProperty("runId").GetString().ShouldBe(winner);
        PostLandEarlyWarning.LockKind(lockPath, winner).ShouldBe("ours");
        PostLandEarlyWarning.LockKind(lockPath, winner == leftRunId ? rightRunId : leftRunId).ShouldBe("busy");
    }

    [Test]
    public async Task Reused_pid_with_an_older_start_does_not_hold_the_lock()
    {
        using var fixture = Fixture.Create();
        fixture.WriteUnitClass("Antiphon.Tests.Fixture", "FixtureUnitTests");
        fixture.WriteTable("src/Fixture.cs", "FixtureUnitTests");
        var started = Process.GetCurrentProcess().StartTime.ToUniversalTime().AddHours(-1);
        fixture.WriteLockAt(Environment.ProcessId, started);

        var plan = await fixture.PlanAsync(fixture.Paths("src/Widget.cs"));
        plan.Exit.ShouldBe(0, plan.Text);
        plan.State.ShouldBe("run", plan.Text);
        plan.State.ShouldNotBe("skipped-busy");
    }

    [Test]
    public void Readonly_git_object_disposes()
    {
        var repo = GitRepo.Create();
        try
        {
            var loose = Directory.EnumerateFiles(
                    Path.Combine(repo.Repo, ".git", "objects"),
                    "*",
                    SearchOption.AllDirectories)
                .First(path => Path.GetFileName(path).Length == 38);
            File.SetAttributes(loose, File.GetAttributes(loose) | FileAttributes.ReadOnly);
            // Linux Directory.Delete ignores a read-only file. A read-only parent is the
            // refusal this host can raise; Git for Windows sets the bit on the loose object.
            var parent = Path.GetDirectoryName(loose)!;
            File.SetAttributes(parent, File.GetAttributes(parent) | FileAttributes.ReadOnly);
            repo.Dispose();
            Directory.Exists(repo.Repo).ShouldBeFalse();
            Directory.Exists(repo.ReceiptRoot).ShouldBeFalse();
        }
        finally
        {
            ReleaseReadOnlyTree(repo.Repo);
            ReleaseReadOnlyTree(repo.ReceiptRoot);
        }
    }

    [Test]
    [Timeout(60_000)]
    public async Task Zero_executed_shard_is_incomplete()
    {
        using var repo = GitRepo.Create();
        var tip = repo.CommitCodeTip();
        var trxPath = Path.Combine(repo.ReceiptRoot, "empty.trx");
        await File.WriteAllTextAsync(
            trxPath,
            "<?xml version=\"1.0\" encoding=\"utf-8\"?><TestRun xmlns=\"http://microsoft.com/schemas/VisualStudio/TeamTest/2010\"><TestDefinitions></TestDefinitions><Results></Results></TestRun>");
        var shim = Path.Combine(repo.ReceiptRoot, "slot-shim.txt");
        var parent = repo.CommitParent(tip);
        var run = await repo.RunDetachedAsync(parent + ".." + tip, repo.Paths("src/Code.cs"), new Dictionary<string, string>
        {
            ["POST_LAND_WARNING_PLATFORM"] = "linux",
            ["POST_LAND_WARNING_SLOT_SHIM"] = shim,
            ["POST_LAND_WARNING_SLOT_SHARD_EXIT"] = "8",
            ["POST_LAND_WARNING_SLOT_TRX"] = trxPath,
        });
        run.Exit.ShouldBe(0, run.Text);
        var receipt = await repo.WaitReceiptAsync(tip, TimeSpan.FromSeconds(20));
        receipt.RootElement.GetProperty("state").GetString().ShouldBe("incomplete");
        (receipt.RootElement.GetProperty("summaryLine").GetString() ?? "").ShouldContain("new-reds=unknown", Case.Sensitive);
        var shard = receipt.RootElement.GetProperty("shards").EnumerateArray().Single();
        shard.GetProperty("exit").GetInt32().ShouldBe(8);
        shard.GetProperty("executed").GetInt32().ShouldBe(0);
    }

    [Test]
    public async Task Doc_sentences_are_present_in_both_owner_files()
    {
        var root = DockerStackDocuments.RepoRoot;
        var testing = await File.ReadAllTextAsync(Path.Combine(root, "docs", "testing-and-build.md"));
        var loop = await File.ReadAllTextAsync(Path.Combine(root, "docs", "orchestration-loop.md"));
        testing.ShouldContain(TestingSentence, Case.Sensitive);
        loop.ShouldContain(OrchestratorSentence, Case.Sensitive);
    }

    private static string SlotHelper => TestHelperOutput.PathOf("Antiphon.ScriptHarnessHost");

    private static int DeadPid()
    {
        for (var pid = 400000; pid < 420000; pid++)
        {
            if (!Directory.Exists("/proc/" + pid.ToString(CultureInfo.InvariantCulture)) && !PostLandEarlyWarning.IsPidAlive(pid))
                return pid;
        }

        return 400000;
    }

    private static void ReleaseReadOnlyTree(string path)
    {
        if (!Directory.Exists(path))
            return;
        ReadOnlyDirectory.Delete(path);
    }

    private static async Task<RealSlotRun> RunRealSlotAsync(int buildExit, int shardExit, string trxBody)
    {
        using var repo = GitRepo.Create();
        var tip = repo.CommitCodeTip();
        var trxPath = Path.Combine(repo.ReceiptRoot, "stub-source.trx");
        await File.WriteAllTextAsync(trxPath, trxBody);
        var marker = Path.Combine(repo.ReceiptRoot, "slot-marker.txt");
        File.Exists(SlotHelper).ShouldBeTrue(SlotHelper);
        // The compiled fake slot: it records its arguments, copies the TRX for a --no-build command and exits.
        var slot = new[]
        {
            "dotnet", SlotHelper, "post-land-slot", marker, trxPath,
            buildExit.ToString(CultureInfo.InvariantCulture), shardExit.ToString(CultureInfo.InvariantCulture),
        };
        var parent = repo.CommitParent(tip);
        var run = await repo.RunDetachedAsync(parent + ".." + tip, repo.Paths("src/Code.cs"), new Dictionary<string, string>
        {
            ["POST_LAND_WARNING_PLATFORM"] = "linux",
        }, slot);
        run.Exit.ShouldBe(0, run.Text);
        var receipt = await repo.WaitReceiptAsync(tip, TimeSpan.FromSeconds(20));
        var markerText = File.Exists(marker) ? await File.ReadAllTextAsync(marker) : "";
        var slotLog = Path.Combine(repo.ReceiptRoot, tip, "slot.log");
        var logText = File.Exists(slotLog) ? await File.ReadAllTextAsync(slotLog) : "";
        return new RealSlotRun(receipt, markerText, logText);
    }

    private sealed class RealSlotRun
    {
        internal RealSlotRun(JsonDocument receipt, string marker, string slotLog)
        {
            Receipt = receipt;
            Marker = marker;
            SlotLog = slotLog;
        }

        internal JsonDocument Receipt { get; }
        internal string Marker { get; }
        internal string SlotLog { get; }
    }

    private static string Trx(params (string ClassName, string Method, string Outcome)[] rows)
    {
        var defs = new StringBuilder();
        var results = new StringBuilder();
        for (var i = 0; i < rows.Length; i++)
        {
            var id = "id" + i.ToString();
            defs.Append("<UnitTest id=\"").Append(id).Append("\"><TestMethod className=\"")
                .Append(rows[i].ClassName).Append("\" name=\"").Append(rows[i].Method).Append("\" /></UnitTest>");
            results.Append("<UnitTestResult testId=\"").Append(id).Append("\" outcome=\"")
                .Append(rows[i].Outcome).Append("\" />");
        }

        return "<?xml version=\"1.0\" encoding=\"utf-8\"?><TestRun xmlns=\"http://microsoft.com/schemas/VisualStudio/TeamTest/2010\"><TestDefinitions>"
            + defs + "</TestDefinitions><Results>" + results + "</Results></TestRun>";
    }

    private static string[] Names(JsonElement root, string property) =>
        root.GetProperty(property).EnumerateArray().Select(item => item.GetString() ?? "").ToArray();

    private static List<(string Namespace, string Name)> Census(string repo)
    {
        var root = Path.Combine(repo, "tests", "Antiphon.Tests");
        var found = new List<(string Namespace, string Name)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
        {
            var relative = file.Replace('\\', '/');
            if (relative.Contains("/bin/", StringComparison.Ordinal) || relative.Contains("/obj/", StringComparison.Ordinal))
                continue;
            var lines = File.ReadAllLines(file);
            var inRaw = RawStringLines(lines);
            var ns = "";
            for (var i = 0; i < lines.Length; i++)
            {
                if (inRaw[i])
                    continue;
                var trim = lines[i].Trim();
                var fileNs = FileNamespace.Match(trim);
                if (fileNs.Success)
                {
                    ns = fileNs.Groups[1].Value;
                    continue;
                }

                var blockNs = BlockNamespace.Match(trim);
                if (blockNs.Success)
                {
                    ns = blockNs.Groups[1].Value;
                    continue;
                }

                var match = ClassLine.Match(trim);
                if (!match.Success)
                    continue;
                var attrs = new List<string>();
                for (var j = i - 1; j >= 0; j--)
                {
                    if (inRaw[j])
                        break;
                    var earlier = lines[j].Trim();
                    if (earlier.Length == 0 || earlier.StartsWith("//", StringComparison.Ordinal))
                        continue;
                    if (earlier.StartsWith("[", StringComparison.Ordinal))
                    {
                        attrs.Add(earlier);
                        continue;
                    }

                    break;
                }

                var unit = attrs.Any(line => line.Contains("Category(\"Unit\")", StringComparison.Ordinal));
                var integration = attrs.Any(line => line.Contains("Category(\"Integration\")", StringComparison.Ordinal));
                if (!unit || integration)
                    continue;
                var hasTest = false;
                for (var k = i + 1; k < lines.Length; k++)
                {
                    if (inRaw[k])
                        continue;
                    var body = lines[k].Trim();
                    if (ClassLine.IsMatch(body))
                        break;
                    if (body.Contains("[Test]", StringComparison.Ordinal)
                        || body.Contains("[Test,", StringComparison.Ordinal)
                        || body.Contains("[TestAttribute", StringComparison.Ordinal))
                    {
                        hasTest = true;
                        break;
                    }
                }

                if (!hasTest)
                    continue;
                var key = ns + "\n" + match.Groups[1].Value;
                if (seen.Add(key))
                    found.Add((ns, match.Groups[1].Value));
            }
        }

        return found;
    }

    // A line inside or on the edge of a raw string literal is fixture text, not a declaration.
    private static bool[] RawStringLines(string[] lines)
    {
        var inRaw = new bool[lines.Length];
        var open = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var runs = RawStringRun.Matches(lines[i]).Count;
            if (open || runs > 0)
                inRaw[i] = true;
            if (runs % 2 == 1)
                open = !open;
        }

        return inRaw;
    }

    private static int CountOf(string text, string token)
    {
        var count = 0;
        var start = 0;
        while (start < text.Length)
        {
            var index = text.IndexOf(token, start, StringComparison.Ordinal);
            if (index < 0)
                break;
            count++;
            start = index + token.Length;
        }

        return count;
    }

    /// <summary>
    /// The impacted-classes selector's contract over the fixture's table: every kind with a glob that matches a
    /// changed path selects its classes (a "windows": "only" kind for the Windows lane alone), and the classes of
    /// "required" or "only" kinds form one Windows treenode filter.
    /// </summary>
    private static PostLandSelection TableSelector(PostLandSelectorRequest request)
    {
        var selection = new PostLandSelection { Ok = true };
        if (string.IsNullOrWhiteSpace(request.Table) || !File.Exists(request.Table))
            return selection;
        using var table = JsonDocument.Parse(File.ReadAllText(request.Table));
        var classes = new SortedSet<string>(StringComparer.Ordinal);
        var windows = new SortedSet<string>(StringComparer.Ordinal);
        if (!table.RootElement.TryGetProperty("kinds", out var kinds))
            return selection;
        foreach (var kind in kinds.EnumerateArray())
        {
            var globs = Texts(kind, "globs").Select(Glob).ToArray();
            if (!request.ChangedPaths.Any(path => globs.Any(glob => glob.IsMatch(path))))
                continue;
            var lane = kind.TryGetProperty("windows", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            foreach (var name in Texts(kind, "classes"))
            {
                if (lane != "only")
                    classes.Add(name);
                if (lane is "required" or "only")
                    windows.Add(name);
            }
        }

        selection.Classes.AddRange(classes);
        if (windows.Count > 0)
            selection.WindowsFilters.Add(PostLandEarlyWarning.ClassFilter(windows));
        return selection;
    }

    private static IEnumerable<string> Texts(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()!).ToArray()
            : Array.Empty<string>();

    private static Regex Glob(string glob) =>
        new("^" + Regex.Escape(glob).Replace(@"\*\*", ".*").Replace(@"\*", "[^/]*").Replace(@"\?", "[^/]") + "$", RegexOptions.CultureInvariant);

    private static StreamWriter Appender(string path) =>
        new(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete), new UTF8Encoding(false)) { AutoFlush = true };

    private class Fixture : IDisposable
    {
        private readonly bool _deleteRepo;
        private readonly List<Task<int>> _lanes = new();

        internal Fixture(string repo, string receiptRoot, bool deleteRepo)
        {
            Repo = repo;
            ReceiptRoot = receiptRoot;
            Directory.CreateDirectory(ReceiptRoot);
            _deleteRepo = deleteRepo;
        }

        internal string Repo { get; }
        internal string ReceiptRoot { get; }

        internal int LaneCount
        {
            get
            {
                lock (_lanes)
                    return _lanes.Count;
            }
        }

        internal static Fixture Create()
        {
            var repo = Directory.CreateTempSubdirectory("post-land-repo-").FullName;
            var receipt = Directory.CreateTempSubdirectory("post-land-receipt-").FullName;
            return new Fixture(repo, receipt, deleteRepo: true);
        }

        internal string Paths(params string[] paths)
        {
            var list = Path.Combine(ReceiptRoot, "paths-" + Guid.NewGuid().ToString("N") + ".txt");
            File.WriteAllText(list, string.Join('\n', paths));
            return list;
        }

        internal void WriteFile(string relative, string content)
        {
            var path = Path.Combine(Repo, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }

        internal void WriteUnitClass(string ns, string name) =>
            WriteClass(ns, name, "Unit");

        internal void WriteIntegrationClass(string ns, string name) =>
            WriteClass(ns, name, "Integration");

        internal void WriteTable(string glob, params string[] classes) =>
            WriteFile("tests/impacted-classes.json", Table(glob, classes));

        internal void WriteWindowsTable(string glob, IReadOnlyList<string> classes, string windowsClass)
        {
            var listed = string.Join(", ", classes.Select(name => "\"" + name + "\""));
            var json = "{\n  \"schema\": 1,\n  \"cache\": \"none\",\n  \"kinds\": [\n    {\n      \"id\": \"mixed\",\n      \"globs\": [\""
                + glob + "\"],\n      \"classes\": [" + listed + "]\n    },\n    {\n      \"id\": \"win\",\n      \"globs\": [\""
                + glob + "\"],\n      \"classes\": [\"" + windowsClass + "\"],\n      \"windows\": \"required\"\n    }\n  ]\n}\n";
            WriteFile("tests/impacted-classes.json", json);
        }

        internal void WriteLock(int pid) =>
            WriteLockAt(pid, DateTime.UtcNow);

        internal void WriteLockAt(int pid, DateTime startedAt) =>
            File.WriteAllText(
                Path.Combine(ReceiptRoot, "lock.json"),
                "{\"pid\":" + pid.ToString() + ",\"startedAt\":\"" + startedAt.ToUniversalTime().ToString("o") + "\"}\n");

        internal void WriteLastStart(DateTime utc) =>
            File.WriteAllText(
                Path.Combine(ReceiptRoot, "last-start.json"),
                "{\"startedAt\":\"" + utc.ToUniversalTime().ToString("o") + "\"}\n");

        internal void WriteTrx(string tip, string shard, string body)
        {
            var dir = Path.Combine(ReceiptRoot, tip);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, shard + ".trx"), body);
        }

        internal void WriteReceipt(string tip, string state, params string[] failures)
        {
            var names = string.Join(",", failures.Select(name => "\"" + name + "\""));
            File.WriteAllText(
                Path.Combine(ReceiptRoot, tip + ".json"),
                "{\"tipSha\":\"" + tip + "\",\"state\":\"" + state + "\",\"failures\":[" + names + "]}\n");
        }

        internal Task<PlanResult> PlanAsync(string fileList) =>
            PlanAsync(fileList, new string('1', 40) + ".." + new string('2', 40));

        internal Task<PlanResult> PlanAsync(string fileList, string range, bool force = false) =>
            RunAsync(plan: true, range: range, fileList: fileList, force: force);

        internal Task<PlanResult> PlanRangeAsync(string range) =>
            RunAsync(plan: true, range: range, fileList: null);

        /// <summary>
        /// The seams as the CLI reads them (the POST_LAND_WARNING_* names), the selector over the fixture's table, and
        /// an in-process launcher for the detached lane that writes the lane's logs as the CLI's --child does.
        /// </summary>
        private PostLandSettings Settings(IReadOnlyDictionary<string, string>? env, IReadOnlyList<string>? slot,
            Func<PostLandSelectorRequest, PostLandSelection>? selector)
        {
            var settings = PostLandSettings.FromEnvironment(
                name => env != null && env.TryGetValue(name, out var value) ? value : null,
                DockerStackDocuments.RepoRoot);
            settings.Selector = selector ?? TableSelector;
            if (slot != null)
                settings.SlotCommand = slot;
            settings.LaunchChild = launch =>
            {
                var lane = Task.Run(() =>
                {
                    CultureInfo.CurrentCulture = WarningCulture;
                    using var stdout = Appender(launch.StdoutLog);
                    using var stderr = Appender(launch.StderrLog);
                    return PostLandEarlyWarning.Run(launch.Options, settings, stdout, stderr);
                });
                lock (_lanes)
                    _lanes.Add(lane);
            };
            return settings;
        }

        /// <summary>antiphon-scripts post-land-early-warning in-process: the same options, -Table when the fixture has one.</summary>
        internal Task<PlanResult> RunAsync(bool plan, string range, string? fileList, bool force = false,
            IReadOnlyDictionary<string, string>? env = null, IReadOnlyList<string>? slot = null,
            Func<PostLandSelectorRequest, PostLandSelection>? selector = null)
        {
            var table = Path.Combine(Repo, "tests", "impacted-classes.json");
            var options = new PostLandOptions
            {
                Plan = plan,
                Force = force,
                Range = range,
                Repo = Repo,
                ReceiptRoot = ReceiptRoot,
                FileList = string.IsNullOrEmpty(fileList) ? null : fileList,
                Table = File.Exists(table) ? table : null,
            };
            var settings = Settings(env, slot, selector);
            return Task.Run(() =>
            {
                CultureInfo.CurrentCulture = WarningCulture;
                var stdout = new StringWriter();
                var stderr = new StringWriter();
                var exit = PostLandEarlyWarning.Run(options, settings, stdout, stderr);
                return PlanResult.Parse(exit, stdout.ToString(), stderr.ToString());
            });
        }

        /// <summary>Waits for every detached lane this fixture started; a lane that threw fails the test.</summary>
        internal async Task WaitLanesAsync(TimeSpan budget)
        {
            Task<int>[] lanes;
            lock (_lanes)
                lanes = _lanes.ToArray();
            await Task.WhenAll(lanes).WaitAsync(budget);
        }

        public void Dispose()
        {
            if (_deleteRepo && Directory.Exists(Repo))
                ReadOnlyDirectory.Delete(Repo);
            if (Directory.Exists(ReceiptRoot) && !ReceiptRoot.StartsWith(DockerStackDocuments.RepoRoot, StringComparison.Ordinal))
                ReadOnlyDirectory.Delete(ReceiptRoot);
        }

        private void WriteClass(string ns, string name, string lane)
        {
            WriteFile(
                "tests/Antiphon.Tests/" + name + ".cs",
                "namespace " + ns + ";\n\n[Category(\"" + lane + "\")]\npublic sealed class " + name + "\n{\n    [Test]\n    public void Holds() { }\n}\n");
        }

        private static string Table(string glob, string[] classes)
        {
            var listed = string.Join(", ", classes.Select(name => "\"" + name + "\""));
            return "{\n  \"schema\": 1,\n  \"cache\": \"none\",\n  \"kinds\": [\n    {\n      \"id\": \"fixture\",\n      \"globs\": [\""
                + glob + "\"],\n      \"classes\": [" + listed + "]\n    }\n  ]\n}\n";
        }
    }

    private sealed class GitRepo : Fixture
    {
        private GitRepo(string repo, string receiptRoot) : base(repo, receiptRoot, deleteRepo: true)
        {
        }

        internal static new GitRepo Create()
        {
            var repo = Directory.CreateTempSubdirectory("post-land-git-").FullName;
            var receipt = Directory.CreateTempSubdirectory("post-land-git-receipt-").FullName;
            var created = new GitRepo(repo, receipt);
            Git(repo, "init", "-b", "master");
            Git(repo, "config", "user.email", "fixture@example.com");
            Git(repo, "config", "user.name", "fixture");
            Git(repo, "config", "commit.gpgsign", "false");
            created.WriteFile("README.md", "fixture\n");
            created.Commit("init", "2026-10-01T00:00:00Z");
            return created;
        }

        internal string CommitCodeTip()
        {
            WriteUnitClass("Antiphon.Tests.Fixture", "FixtureUnitTests");
            WriteTable("src/Code.cs", "FixtureUnitTests");
            WriteFile("src/Code.cs", "class Code { }\n");
            return Commit("tip", "2026-11-04T00:00:00Z");
        }

        internal string CommitParent(string tip)
        {
            var shown = Git(Repo, "rev-parse", tip + "^");
            return shown.Trim();
        }

        internal Task<PlanResult> RunDetachedAsync(string range, string fileList, Dictionary<string, string> env, IReadOnlyList<string>? slot = null) =>
            RunAsync(plan: false, range: range, fileList: fileList, env: env, slot: slot);

        internal async Task<JsonDocument> WaitReceiptAsync(string tip, TimeSpan budget)
        {
            await WaitLanesAsync(budget);
            var path = Path.Combine(ReceiptRoot, tip + ".json");
            var lockPath = Path.Combine(ReceiptRoot, "lock.json");
            var deadline = DateTime.UtcNow + budget;
            while (DateTime.UtcNow < deadline)
            {
                if (File.Exists(path) && !File.Exists(lockPath))
                    return JsonDocument.Parse(await File.ReadAllTextAsync(path));
                await Task.Delay(100);
            }

            throw new TimeoutException("receipt missing at " + path);
        }

        internal string Commit(string message, string date)
        {
            Git(Repo, "add", "-A");
            var psi = GitStart(Repo, "commit", "--no-gpg-sign", "-m", message);
            psi.Environment["GIT_AUTHOR_DATE"] = date;
            psi.Environment["GIT_COMMITTER_DATE"] = date;
            var result = GitWait(psi);
            result.Exit.ShouldBe(0, result.Text);
            return Git(Repo, "rev-parse", "HEAD").Trim();
        }

        private static string Git(string repo, params string[] args)
        {
            var result = GitWait(GitStart(repo, args));
            result.Exit.ShouldBe(0, result.Text);
            return result.Stdout;
        }

        private static ProcessStartInfo GitStart(string repo, params string[] args)
        {
            var start = new ProcessStartInfo("git")
            {
                WorkingDirectory = repo,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            foreach (var arg in args)
                start.ArgumentList.Add(arg);
            start.Environment["GIT_AUTHOR_NAME"] = "fixture";
            start.Environment["GIT_AUTHOR_EMAIL"] = "fixture@example.com";
            start.Environment["GIT_COMMITTER_NAME"] = "fixture";
            start.Environment["GIT_COMMITTER_EMAIL"] = "fixture@example.com";
            return start;
        }

        private static (int Exit, string Stdout, string Text) GitWait(ProcessStartInfo start)
        {
            using var process = Process.Start(start) ?? throw new InvalidOperationException("git did not start");
            var stdout = process.StandardOutput.ReadToEnd();
            var stderr = process.StandardError.ReadToEnd();
            process.WaitForExit();
            return (process.ExitCode, stdout, stdout + stderr);
        }
    }

    private sealed class PlanResult
    {
        private PlanResult(int exit, string stdout, string text, JsonDocument? document)
        {
            Exit = exit;
            Stdout = stdout;
            Text = text;
            Document = document;
        }

        internal int Exit { get; }
        internal string Stdout { get; }
        internal string Text { get; }
        private JsonDocument? Document { get; }
        internal JsonElement Root => Document!.RootElement;
        internal string State => Root.GetProperty("state").GetString() ?? "";
        internal List<JsonElement> Shards => Root.GetProperty("shards").EnumerateArray().ToList();

        internal static PlanResult Parse(int exit, string stdout, string stderr)
        {
            JsonDocument? document = null;
            var body = stdout.Trim();
            var start = body.IndexOf('{');
            var end = body.LastIndexOf('}');
            if (start >= 0 && end > start)
            {
                try
                {
                    document = JsonDocument.Parse(body[start..(end + 1)]);
                }
                catch (JsonException)
                {
                    document = null;
                }
            }

            return new PlanResult(exit, stdout, stdout + "\n" + stderr, document);
        }
    }
}
