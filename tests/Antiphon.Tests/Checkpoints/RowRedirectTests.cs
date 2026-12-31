using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;
using Antiphon.Checkpoints;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

/// <summary>
/// A plan row builds one project but names a class that has since moved to another. The run sends the row to the project
/// that compiles the class, says so, and records it in the receipt. A fake driver stands in for dotnet; the sample
/// checkout holds small source and project files and no git repository.
/// </summary>
[Category("Unit")]
public sealed class RowRedirectTests : CheckpointTestBase
{
    private static readonly string Sha = CheckpointReportFixture.Sha;
    private const string Alpha = "tests/Alpha.Tests";
    private const string Beta = "tests/Beta.Tests";

    [Test]
    [Arguments("/*/*/StaysTests/*")]
    [Arguments("/*/Samples/(StaysTests*)|(NestedHomeTests*)/*")]
    [Arguments("/*/*/Stays*/*")]
    [Arguments("/*/*/*/*[Category=Unit]")]
    public void A_row_whose_classes_are_in_its_project_is_left_alone(string filter)
    {
        var (repo, manifest) = Lookup((Alpha, filter, "3"));
        var before = ManifestLoader.ToYaml(manifest);

        Apply(manifest, repo).ShouldBeEmpty();

        ManifestLoader.ToYaml(manifest).ShouldBe(before);
        before.ShouldNotContain("redirects:");
    }

    [Test]
    public void A_project_that_links_the_class_owns_it_for_its_own_rows()
    {
        var (repo, manifest) = Lookup(("tests/Gamma.Tests", "/*/*/LinkedTests/*", "1"));
        Apply(manifest, repo).ShouldBeEmpty();
        manifest.Redirects.ShouldBeNull();
    }

    [Test]
    [Arguments("/*/*/MovedTests/*", "MovedTests")]
    // In Alpha's folder, left out of Alpha and compiled by Beta: the folder is not the owner.
    [Arguments("/*/*/LeftOutTests/*", "LeftOutTests")]
    public void A_row_whose_only_class_moved_keeps_its_id_filter_and_min(string filter, string name)
    {
        var (repo, manifest) = Lookup((Alpha, filter, "7"));

        Apply(manifest, repo).ShouldBe([$"REDIRECT CP-1 class={name} from={Alpha} to={Beta} runs=CP-1"]);

        var row = manifest.Checkpoints.ShouldHaveSingleItem();
        (row.Id, row.Filter, row.MinExecuted).ShouldBe(("CP-1", filter, 7));
        manifest.Builds.Single(build => build.Id == row.Build).Project.ShouldBe(Beta);
        ManifestValidator.Validate(manifest, repo);
    }

    [Test]
    public void A_row_over_two_projects_becomes_one_run_row_each_and_keeps_its_min_for_the_total()
    {
        var (repo, manifest) = Lookup((Alpha, "/*/*/(StaysTests*)|(MovedTests*)|(LeftOutTests*)/*", "9"), (Alpha, "/*/*/StaysTests/*", "1"));
        var rows = new List<string> { "CP-1" };

        var lines = Apply(manifest, repo, rows);

        lines.ShouldBe([
            $"REDIRECT CP-1 class=StaysTests* from={Alpha} to={Alpha} runs=CP-1.alpha.tests",
            $"REDIRECT CP-1 class=MovedTests* from={Alpha} to={Beta} runs=CP-1.beta.tests",
            $"REDIRECT CP-1 class=LeftOutTests* from={Alpha} to={Beta} runs=CP-1.beta.tests",
            "REDIRECT CP-1 total min=9 parts=2",
        ]);
        rows.ShouldBe(["CP-1.alpha.tests", "CP-1.beta.tests"]);
        manifest.Checkpoints.Select(row => (row.Id, row.Filter, row.MinExecuted)).ShouldBe([
            ("CP-1.alpha.tests", "/*/*/(StaysTests*)/*", 1),
            ("CP-1.beta.tests", "/*/*/(MovedTests*)|(LeftOutTests*)/*", 1),
            ("CP-2", "/*/*/StaysTests/*", 1),
        ]);
        var loaded = ManifestLoader.LoadYaml(ManifestLoader.ToYaml(manifest), repo);
        loaded.Redirects.ShouldNotBeNull().Single().Min.ShouldBe(9);
        // The whole row is selected or none of it: a part alone would skip the total.
        Should.Throw<ManifestValidationException>(() => Apply(loaded, repo, ["CP-1.beta.tests"])).Message.ShouldContain("select CP-1");
    }

    [Test]
    [Arguments("/*/*/LinkedTests/*", "is ambiguous: it is compiled by tests/Beta.Tests, tests/Gamma.Tests")]
    [Arguments("/*/*/Mov*Tests/*", "is a wildcard, which is not guessed; it matches classes in tests/Beta.Tests")]
    [Arguments("/*/*/Moved*/*", "is a wildcard, which is not guessed")]
    [Arguments("/*/Samples.Other/MovedTests/*", "is not declared in namespace Samples.Other, only in Samples")]
    [Arguments("/*/*/LiveTests/*", "lives in tests/Live.Tests, which tests/test-selection-policy.json does not list as an unattended suite")]
    // Alpha's own SameNameTests was deleted; the one in Beta is not the class the row was written for.
    [Arguments("/*/*/SameNameTests/*", "is declared in tests/Beta.Tests in namespace Elsewhere, which tests/Alpha.Tests does not share, so it may be a different class of the same name")]
    [Arguments("/*/*/NeverWrittenTests/*", "is declared nowhere under tests/: it was deleted or never written, so the row cannot pass")]
    [Arguments("/*/*/RetiredTests/*", "is gone: tests/checkpoint-retired-selections.json lists it as retired, so the row cannot pass")]
    [Arguments("/*/*/*/Some_method*", "names methods and no class, so its project is not checked")]
    public void A_name_that_has_no_one_owner_keeps_its_project_and_says_why(string filter, string reason)
    {
        var (repo, manifest) = Lookup((Alpha, filter, "1"));
        var before = ManifestLoader.ToYaml(manifest);

        Apply(manifest, repo).ShouldHaveSingleItem().ShouldContain(reason);

        ManifestLoader.ToYaml(manifest).ShouldBe(before);
    }

    [Test]
    [Arguments("proof")]
    [Arguments("merge")]
    [Arguments("repeat")]
    [Arguments("conditional")]
    public void A_row_that_must_run_as_written_is_not_redirected(string mode)
    {
        var (repo, manifest) = Lookup((Alpha, "/*/*/MovedTests/*", "1"));
        var row = manifest.Checkpoints.Single();
        if (mode == "merge") row.Id = "CP-merge-subset-tests";
        if (mode == "repeat") row.Repeat = 2;
        if (mode == "conditional") row.ConditionalSkips = "sample-contract";
        var before = ManifestLoader.ToYaml(manifest);

        var line = Apply(manifest, repo, proof: mode == "proof" ? "a strict-source run" : null).ShouldHaveSingleItem();

        line.ShouldStartWith("REDIRECT REFUSED " + row.Id + " class=MovedTests from=" + Alpha + " to=" + Beta);
        ManifestLoader.ToYaml(manifest).ShouldBe(before);
    }

    [Test]
    public void A_manifest_that_is_already_redirected_cannot_start_a_proof_run()
    {
        var (repo, manifest) = Lookup((Alpha, "/*/*/MovedTests/*", "1"));
        Apply(manifest, repo).ShouldHaveSingleItem();
        Should.Throw<ManifestValidationException>(() => Apply(manifest, repo, proof: "a strict-source run")).Message.ShouldContain("already redirects CP-1");
    }

    [Test]
    public async Task Import_reports_the_redirect_and_writes_the_plans_own_rows()
    {
        var repo = Repo(TempDir(), (Alpha, "/*/*/MovedTests/*", "1"));
        var expected = ManifestLoader.LoadYaml(ManifestLoader.ToYaml(PlanTableImporter.ImportFile(Path.Combine(repo, Plan)).Manifest!), repo);
        var written = Path.Combine(repo, "out.yaml");
        var output = new StringWriter();

        (await Antiphon.Checkpoints.Program.RunAsync(["import", "--plan", Path.Combine(repo, Plan), "--repo-root", repo, "--out", written],
            new CheckpointApp.Runtime { Output = output })).ShouldBe(0);

        output.ToString().ShouldContain($"REDIRECT CP-1 class=MovedTests from={Alpha} to={Beta} runs=CP-1");
        ManifestLoader.ToYaml(ManifestLoader.LoadFile(written, repo)).ShouldBe(ManifestLoader.ToYaml(expected));
    }

    [Test]
    public async Task A_split_row_builds_both_projects_and_its_receipt_answers_for_the_plans_id()
    {
        var run = await SplitRun.Value;

        run.Exit.ShouldBe(ExitCodes.Green, run.Output);
        run.Output.ShouldContain($"REDIRECT CP-1 class=MovedTests* from={Alpha} to={Beta} runs=CP-1.beta.tests");
        run.Builds.ShouldBe([Alpha, Beta], ignoreOrder: true);
        var redirect = run.Report.Redirects.ShouldNotBeNull().ShouldHaveSingleItem();
        (redirect.Row, redirect.Min, redirect.Executed).ShouldBe(("CP-1", 5, 6));
        File.ReadAllText(Path.Combine(run.Directory, "report.md")).ShouldContain("REDIRECT CP-1 total min=5 parts=2 executed=6");
        (await Validate(run.Directory, "CP-1")).ShouldContain("CHECKPOINT SOURCE VALID");
        (await Validate(run.Directory, "CP-1,CP-9")).ShouldContain("INVALID reason=selected_rows_missing");
    }

    [Test]
    [Arguments(false, "ConPTY [requires:windows]", 3, ExitCodes.Green)]
    [Arguments(true, "procfs [requires:linux]", 3, ExitCodes.Green)]
    [Arguments(false, "procfs [requires:linux]", 3, ExitCodes.RosterOrMin)]
    [Arguments(false, "pwsh not on PATH", 3, ExitCodes.RosterOrMin)]
    [Arguments(false, "ConPTY [requires:windows]", 4, ExitCodes.RosterOrMin)]
    public async Task A_split_minimum_discounts_only_other_host_skips_in_run_merge_and_validation(
        bool windows, string reason, int minimum, int expected)
    {
        var run = await Run("/*/*/(StaysTests*)|(MovedTests*)/*", minimum, (_, _) => 1, reason, windows);

        run.Exit.ShouldBe(expected, run.Report.Reason);
        run.Report.Rows.ShouldAllBe(row => row.State == "green");
        run.Report.Rows.Sum(row => row.Skipped).ShouldBe(1);
        var redirect = run.Report.Redirects.ShouldNotBeNull().ShouldHaveSingleItem();
        (redirect.Min, redirect.Executed).ShouldBe((minimum, 2));
        ReportMerger.Merge([run.Report, run.Report]).ExitCode.ShouldBe(expected);
        (await Validate(run.Directory, "CP-1")).ShouldContain(expected == ExitCodes.Green
            ? "CHECKPOINT SOURCE VALID" : "INVALID reason=redirect_total_below_min");
    }

    [Test]
    public async Task A_split_row_below_its_min_in_total_fails_although_each_part_is_green()
    {
        var run = await Run("/*/*/(StaysTests*)|(MovedTests*)/*", min: 7, (_, _) => 3);

        run.Exit.ShouldBe(ExitCodes.RosterOrMin);
        run.Report.Rows.ShouldAllBe(row => row.State == "green");
        run.Report.Reason.ShouldBe("redirect-total-below-min: CP-1 executed=6 min=7");
        (await Validate(run.Directory, "CP-1")).ShouldContain("INVALID");
    }

    [Test]
    public async Task A_part_that_selects_nothing_fails_although_the_total_holds()
    {
        var run = await Run("/*/*/(StaysTests*)|(MovedTests*)/*", min: 5, (project, _) => project == Beta ? 0 : 9);

        run.Exit.ShouldBe(ExitCodes.RosterOrMin);
        run.Report.Rows.Single(row => row.Id == "CP-1.beta.tests").State.ShouldBe("zero-tests-executed");
    }

    [Test]
    public async Task A_deleted_class_beside_a_moved_one_never_passes()
    {
        var run = await Run("/*/*/(MovedTests*)|(RetiredTests*)/*", min: 1, (project, _) => project == Beta ? 9 : 0);

        run.Exit.ShouldBe(ExitCodes.RosterOrMin);
        run.Output.ShouldContain("CLASS-OWNER CP-1 class=RetiredTests* is gone");
    }

    [Test]
    public async Task A_strict_run_keeps_the_plans_project_and_says_so()
    {
        var run = await Run("/*/*/MovedTests/*", min: 1, (project, _) => project == Beta ? 3 : 0, flags: ["--strict-source"]);

        run.Exit.ShouldBe(ExitCodes.RosterOrMin);
        run.Output.ShouldContain($"REDIRECT REFUSED CP-1 class=MovedTests from={Alpha} to={Beta}: a strict-source run needs the row exactly as written");
        run.Builds.ShouldBe([Alpha]);
        run.Report.Redirects.ShouldBeNull();
    }

    [Test]
    public async Task A_receipt_without_a_redirect_has_no_redirect_property()
    {
        var run = await Run("/*/*/StaysTests/*", min: 1, (_, _) => 1);
        run.Exit.ShouldBe(ExitCodes.Green, run.Output);
        File.ReadAllText(Path.Combine(run.Directory, "report.json")).ShouldNotContain("\"redirects\"");
        File.ReadAllText(Path.Combine(run.Directory, "manifest.resolved.yaml")).ShouldNotContain("redirects:");
        run.Output.ShouldNotContain("CP-1");
    }

    [Test]
    public async Task A_receipt_whose_redirect_does_not_hold_is_refused()
    {
        var run = await SplitRun.Value;
        ReportModel Copy() => JsonSerializer.Deserialize<ReportModel>(JsonSerializer.Serialize(run.Report, ReportWriter.Json), ReportWriter.Json)!;
        string? Admit(Action<ReportModel> change)
        {
            var report = Copy();
            change(report);
            return RowRedirects.Admit(report, ["CP-1"], out _);
        }

        Admit(_ => { }).ShouldBeNull("control");
        Admit(report => report.Builds.Single(build => build.Project == Beta).Project = Alpha).ShouldBe("redirect_project_mismatch");
        Admit(report => report.Rows.RemoveAt(1)).ShouldBe("redirect_project_mismatch");
        Admit(report => report.Redirects![0].Min = 7).ShouldBe("redirect_total_below_min");
        Admit(report => report.Source.SourceMode = "strict").ShouldBe("redirect_in_strict_receipt");

        // The validate verb asks the same question, of a copy: the run is shared.
        var own = Path.Combine(TempDir(), Path.GetFileName(run.Directory));
        foreach (var from in Directory.EnumerateFiles(run.Directory, "*", SearchOption.AllDirectories))
        {
            // The ownership record names the run's own folder; a copy of the evidence has no executor to own.
            if (Path.GetFileName(from) == RunOwnershipStore.FileName) continue;
            var to = Path.Combine(own, Path.GetRelativePath(run.Directory, from));
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(from, to);
        }
        (await Validate(own, "CP-1")).ShouldContain("CHECKPOINT SOURCE VALID", customMessage: "control: the copy itself is a valid receipt");
        var changed = Copy();
        changed.Redirects![0].Min = 7;
        File.WriteAllText(Path.Combine(own, "report.json"), JsonSerializer.Serialize(changed, ReportWriter.Json));
        (await Validate(own, "CP-1")).ShouldContain("INVALID reason=redirect_total_below_min");
    }

    [Test]
    public async Task A_merged_report_judges_the_total_again()
    {
        var run = await SplitRun.Value;
        ReportModel Copy() => JsonSerializer.Deserialize<ReportModel>(JsonSerializer.Serialize(run.Report, ReportWriter.Json), ReportWriter.Json)!;
        ReportMerger.Merge([Copy(), Copy()]).ExitCode.ShouldBe(ExitCodes.Green);

        var later = Copy();
        later.EndedAt = later.EndedAt.AddMinutes(1);
        later.Rows.Single(row => row.Id == "CP-1.beta.tests").Executed = 1;
        var merged = ReportMerger.Merge([Copy(), later]);
        merged.ExitCode.ShouldBe(ExitCodes.RosterOrMin);
        merged.Reason.ShouldBe("redirect-total-below-min: CP-1 executed=4 min=5");

        later.Redirects![0].Parts.RemoveAt(1);
        Should.Throw<InvalidOperationException>(() => ReportMerger.Merge([Copy(), later])).Message.ShouldContain("incompatible redirects");
    }

    private const string Plan = "docs/superpowers/plans/sample.md";

    private sealed record RunOutcome(int Exit, string Output, string Directory, string[] Builds, ReportModel Report);

    // The lookups only read the sample checkout, so they share one, and the tests that look at the same finished run share
    // that run. Each plan is imported from its text under the plan's own path; the run verb and the import verb read theirs
    // from disk. Nothing may change either one: ReleaseShared compares every file with what was first written. Each has a
    // scope of its own: both can be made at the same time, and a scope is for one thread.
    private static readonly CheckpointTestScope RepoScope = new();
    private static readonly CheckpointTestScope RunScope = new();
    private static readonly Lazy<(string Root, string Files)> SharedRepo = new(() =>
    {
        var root = RepoScope.TempDir();
        WriteTree(root);
        return (root, Listing(root));
    });
    private static readonly Lazy<Task<RunOutcome>> SplitRun = new(async () =>
    {
        var run = await Run(RunScope.TempDir, "/*/*/(StaysTests*)|(MovedTests*)/*", min: 5, (_, _) => 3);
        _splitRunFiles = Listing(run.Directory);
        return run;
    });
    private static string? _splitRunFiles;

    [After(Class)]
    public static async Task ReleaseShared()
    {
        try
        {
            if (SharedRepo.IsValueCreated) Listing(SharedRepo.Value.Root).ShouldBe(SharedRepo.Value.Files, "a test changed the shared checkout");
            if (_splitRunFiles is not null) Listing((await SplitRun.Value).Directory).ShouldBe(_splitRunFiles, "a test changed the shared run");
        }
        finally
        {
            try { await RepoScope.DisposeAsync(); }
            finally { await RunScope.DisposeAsync(); }
        }
    }

    private static string Listing(string root) => string.Join("\n", Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
        .Order(StringComparer.Ordinal).Select(file => Path.GetRelativePath(root, file) + " " + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)))));

    private static (string Repo, CheckpointManifest Manifest) Lookup(params (string Project, string Filter, string Min)[] rows)
    {
        var repo = SharedRepo.Value.Root;
        var imported = PlanTableImporter.ImportMarkdown(PlanText(rows), Path.Combine(repo, Plan), isWindows: false);
        imported.ExitCode.ShouldBe(0, imported.Error);
        return (repo, imported.Manifest!);
    }

    private static IReadOnlyList<string> Apply(CheckpointManifest manifest, string repo, List<string>? rows = null, string? proof = null) =>
        RowRedirects.Apply(manifest, rows ?? [], repo, proof, keepTotal: false);

    // The run verb up to its launch; then its resolved manifest and request in a fresh run folder and the executor in
    // this process.
    private Task<RunOutcome> Run(string filter, int min, Func<string, string, int> cases,
        string? betaSkip = null, bool windows = false, params string[] flags) => Run(TempDir, filter, min, cases, betaSkip, windows, flags);

    private static async Task<RunOutcome> Run(Func<string> tempDir, string filter, int min, Func<string, string, int> cases,
        string? betaSkip = null, bool windows = false, params string[] flags)
    {
        var repo = Repo(tempDir(), (Alpha, filter, min.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        var source = CheckpointReportFixture.Observe(Sha, 0);
        var output = new StringWriter();
        string? directory = null;
        (await Antiphon.Checkpoints.Program.RunAsync(
            ["run", "--plan", Path.Combine(repo, Plan), "--repo-root", repo, "--slots", "off", "--expected-source-sha", Sha, .. flags],
            new CheckpointApp.Runtime
            {
                Output = output, EnvironmentLookup = _ => null, ToolDirectory = TinyToolDirectory(tempDir()), Launch = _ => Environment.ProcessId,
                Wait = path => { directory = path; return Task.FromResult(0); }, SourceCapture = _ => source, SourceBranch = "fixture",
            })).ShouldBe(0, output.ToString());

        var request = JsonSerializer.Deserialize<RunRequest>(File.ReadAllText(Path.Combine(directory!, "request.json")), CheckpointApp.Json)!;
        directory = CheckpointApp.CreateRun(ManifestLoader.LoadFile(Path.Combine(directory!, "manifest.resolved.yaml"), repo), request, repo,
            new CheckpointApp.Runtime { SourceCapture = _ => source, SourceBranch = "fixture" });

        var driver = new FakeDriver();
        driver.When(CheckpointFixtures.IsRun, (call, _) =>
        {
            var arguments = call.Arguments.ToList();
            var project = arguments[arguments.IndexOf("--project") + 1];
            var results = arguments[arguments.IndexOf("--treenode-filter") + 1].Split('/')[3].Split('|')
                .Select(operand => operand.Trim('(', ')').TrimEnd('*'))
                .SelectMany(name => Enumerable.Range(0, cases(project, name)).Select(at => ($"Samples.{name}.case{at}", "Passed"))).ToList();
            var trx = CheckpointFixtures.TrxFile(call);
            if (project == Beta && betaSkip is not null)
                results.Add(("Samples.MovedTests.native", "NotExecuted"));
            CheckpointFixtures.WriteResults(trx, results.ToArray());
            if (project == Beta && betaSkip is not null)
            {
                var doc = XDocument.Load(trx);
                var ns = doc.Root!.Name.Namespace;
                doc.Descendants(ns + "UnitTestResult").Last().Add(
                    new XElement(ns + "Output", new XElement(ns + "DebugTrace", "Skipped: " + betaSkip)));
                doc.Descendants(ns + "Counters").Single().SetAttributeValue("notExecuted", 1);
                doc.Save(trx);
            }
            return Task.FromResult(new DriverResult(0, "", ""));
        });
        var exit = await CheckpointApp.ExecuteAsync(directory, CancellationToken.None, new CheckpointApp.Runtime
        {
            Driver = driver, Slots = new FixedSlotClient("off"), SourceCapture = _ => source, EnvironmentLookup = _ => null,
            Platform = new FakePlatform { IsWindows = windows }, ReportHost = new ReportHost { Os = windows ? "Windows" : "Linux" },
            HostSnapshotText = "fixture", GitSnapshotText = "fixture", Output = TextWriter.Null,
        });
        return new RunOutcome(exit, output.ToString(), directory,
            driver.Calls.Where(CheckpointFixtures.IsBuild).Select(call => call.Arguments[1]).ToArray(),
            JsonSerializer.Deserialize<ReportModel>(File.ReadAllText(Path.Combine(directory, "report.json")), ReportWriter.Json)!);
    }

    private static async Task<string> Validate(string run, string rows)
    {
        var output = new StringWriter();
        await Antiphon.Checkpoints.Program.RunAsync(
            ["validate", "--evidence", Path.Combine(run, "report.json"), "--expected-source-sha", Sha, "--rows", rows, "--verify-pack"],
            new CheckpointApp.Runtime { Output = output });
        return output.ToString();
    }

    private static string Repo(string root, params (string Project, string Filter, string Min)[] rows)
    {
        WriteTree(root);
        var plan = Path.Combine(root, Plan);
        Directory.CreateDirectory(Path.GetDirectoryName(plan)!);
        File.WriteAllText(plan, PlanText(rows));
        return root;
    }

    private static string PlanText((string Project, string Filter, string Min)[] rows) =>
        "### Checkpoints\n\n| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |\n|---|---|---|---|---|---|---|---:|---:|\n"
            + string.Concat(rows.Select((row, at) => $"| CP-{at + 1} | S1 | `{row.Project} -> bin-{at + 1}/` | g | `{row.Filter.Replace("|", "\\|", StringComparison.Ordinal)}` | V-1 | ok | {row.Min} | 1 |\n"));

    private static void WriteTree(string root)
    {
        void Write(string path, string text)
        {
            var full = Path.Combine(root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, text);
        }
        void Class(string path, params string[] names) => Write(path, "namespace Samples;\n\n" + string.Join("\n", names.Select(name => $"public sealed class {name}\n{{\n}}\n")));
        void Project(string name, string items = "") =>
            Write($"tests/{name}/{name}.csproj", $"<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup>{items}</ItemGroup></Project>");

        Project("Alpha.Tests", "<Compile Remove=\"LeftOutTests.cs\" />");
        Class("tests/Alpha.Tests/StaysTests.cs", "StaysTests", "NestedHomeTests");
        Class("tests/Alpha.Tests/LeftOutTests.cs", "LeftOutTests");
        Project("Beta.Tests", "<Compile Include=\"..\\Alpha.Tests\\LeftOutTests.cs\" Link=\"LeftOutTests.cs\" />");
        Class("tests/Beta.Tests/Application/MovedTests.cs", "MovedTests");
        Class("tests/Beta.Tests/LinkedTests.cs", "LinkedTests");
        Write("tests/Beta.Tests/SameNameTests.cs", "namespace Elsewhere;\n\npublic sealed class SameNameTests\n{\n}\n");
        Project("Gamma.Tests", "<Compile Include=\"../Beta.Tests/Linked*.cs\" />");
        Project("Live.Tests");
        Class("tests/Live.Tests/LiveTests.cs", "LiveTests");
        static string[] Files(params string[] names) => names.Select(name => $"tests/{name}/{name}.csproj").ToArray();
        Write(TestProjectOwners.CatalogPath, JsonSerializer.Serialize(new
        {
            sets = new object[]
            {
                new { id = "ordinary", eligibility = "unattended", remainderProjects = Files("Alpha.Tests", "Beta.Tests", "Gamma.Tests") },
                new { id = "live", eligibility = "manual", remainderProjects = Files("Live.Tests") },
            },
        }));
        Write(RetiredSelections.LedgerPath, JsonSerializer.Serialize(new
        {
            schema = 1,
            plans = new Dictionary<string, object> { [Plan] = new Dictionary<string, string[]> { ["CP-1"] = ["RetiredTests", "RetiredTests*"] } },
        }));
    }
}
