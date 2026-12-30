using System.Reflection;
using System.Text.Json;
using Antiphon.Checkpoints;
using Antiphon.Tests.TestHelpers;
using Microsoft.Testing.Platform.Extensions.Messages;
using Microsoft.Testing.Platform.Requests;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// CARD-1783. The Merge batch and the rc cut always run one fixed high-radius
/// subset. These witnesses fail while that subset is absent from the Merge
/// process or from impacted-classes --merge-subset (Antiphon.Nightly.ImpactedClasses, run in process).
/// </summary>
[Category("Unit")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class MergeHighRadiusSubsetTests
{
    [Test]
    public async Task C2082_Merge_executes_invariants_on_empty_and_unrelated_diffs()
    {
        const string category = "/*/*.Invariants/*/*";
        var root = Root();
        string[] expectedOwners =
        [
            "tests/Antiphon.Agents.Pty.Tests", "tests/Antiphon.E2E", "tests/Antiphon.GitInProcess.Tests", "tests/Antiphon.MarkdownPdf.Tests",
            "tests/Antiphon.Messaging.Tests", "tests/Antiphon.PtyHost.Tests", "tests/Antiphon.Resilience.Tests",
            "tests/Antiphon.Server.DesktopLegacyRelease.Tests", "tests/Antiphon.Server.Git.Tests", "tests/Antiphon.Server.PhoneHome.Tests",
            "tests/Antiphon.Server.RunnerSettlement.Tests", "tests/Antiphon.Server.TaskCommits.Tests",
            "tests/Antiphon.Server.WorktreeCleanup.Tests", "tests/Antiphon.ServerStack.Tests",
            "tests/Antiphon.SessionRunner.Tests", "tests/Antiphon.TestHarness.Tests", "tests/Antiphon.Tests", "tests/Antiphon.Tests.AssemblyCensus",
            "tests/Antiphon.Tests.Invariants", "tests/Antiphon.Tests.Release", "tests/Antiphon.Tests.Scripts", "tests/Antiphon.Tests.Tui",
        ];
        var standaloneRun = await RunAsync(root, "--repository-invariants", "--json");
        standaloneRun.Exit.ShouldBe(0, standaloneRun.Text);
        using var standalone = JsonDocument.Parse(standaloneRun.Stdout);
        string[] Invariants(JsonElement payload, string lane) => payload.GetProperty(lane).EnumerateArray()
            .Where(row => row.GetProperty("id").GetString()!.StartsWith("CP-invariants-", StringComparison.Ordinal))
            .Select(row => row.GetProperty("project").GetString() + "\0" + row.GetProperty("treenodeFilter").GetString()).ToArray();
        foreach (var range in new[] { "HEAD..HEAD", QuietRange, RemoteScriptsRange })
        {
            using var result = await SelectMergeAsync(root, range);
            var payload = result.RootElement;
            var filters = payload.GetProperty("filters").EnumerateArray().ToArray();
            var invariants = Invariants(payload, "filters");
            invariants.ShouldBe(Invariants(standalone.RootElement, "filters"), range);
            Invariants(payload, "windowsFilters").ShouldBe(Invariants(standalone.RootElement, "windowsFilters"), range);
            var owners = invariants.Select(row => row.Split('\0')[0]).Distinct().ToArray();
            owners.ShouldBe(expectedOwners, ignoreOrder: true);
            var ordinary = filters.Where(row => !row.GetProperty("id").GetString()!.StartsWith("CP-invariants-", StringComparison.Ordinal))
                .Select(row => row.GetProperty("treenodeFilter").GetString()).ToArray();
            ordinary.ShouldContain(filter => filter!.Contains("CheckpointReceiptSafetyTests", StringComparison.Ordinal));
            ordinary.ShouldAllBe(filter => !filter!.Contains("AppDbContextModelTests", StringComparison.Ordinal));
            var markdown = """
                ### Checkpoints

                | CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
                |---|---|---|---|---|---|---|---|---|
                """;
            foreach (var (row, index) in invariants.Select((row, index) => (row, index)))
            {
                var fields = row.Split('\0');
                markdown += $"\n| CP-{index + 1} | S3 | {fields[0]} -> bin-c2082-fixture-{index}/ | invariants | {fields[1]} | V-4 | green | 1 | 2 |";
            }
            var imported = PlanTableImporter.ImportMarkdown(markdown);
            imported.ExitCode.ShouldBe(0, imported.Error);
            imported.Manifest.ShouldNotBeNull().Checkpoints.Select(row => row.Filter)
                .ShouldBe(invariants.Select(row => row.Split('\0')[1]));
        }
        File.ReadAllText(Path.Combine(root, "docs/testing-and-build.md")).ShouldContain(category);
        File.ReadAllText(Path.Combine(root, "docs/testing-and-build.md")).ShouldContain("impacted-classes --repository-invariants --json");
        File.ReadAllText(Path.Combine(root, "docs/orchestration-loop.md")).ShouldContain("--require-windows-host");

        using var native = Antiphon.Tests.Scripts.Nightly.NightlyFixture.Create("c2082-native-receipt");
        var receipt = CheckpointReportFixture.CountReport();
        var path = Path.Combine(native.Root, "report.json");
        async Task<(int Exit, string Output)> Validate(string host, string row)
        {
            receipt.Host.Os = host;
            await File.WriteAllTextAsync(path, ReportWriter.JsonText(receipt));
            using var output = new StringWriter();
            var exit = await Antiphon.Checkpoints.Program.RunAsync(
                ["validate", "--evidence", path, "--expected-source-sha", receipt.Commit, "--rows", row, "--require-windows-host"],
                new CheckpointApp.Runtime { RepoRoot = root, Output = output });
            return (exit, output.ToString());
        }
        var nativeRow = receipt.Rows.Single().Id;
        (await Validate("Microsoft Windows 10.0.19045", nativeRow)).Exit.ShouldBe(0);
        var substituted = await Validate("Debian GNU/Linux 12 (bookworm)", nativeRow);
        substituted.Exit.ShouldBe(2);
        substituted.Output.ShouldContain("receipt_host_not_windows");
        var missing = await Validate("Microsoft Windows 10.0.19045", "CP-999");
        missing.Exit.ShouldBe(2);
        missing.Output.ShouldContain("selected_rows_missing");
    }

    [Test]
    [Arguments("strict")]
    [Arguments("head")]
    [Arguments(null)]
    public async Task C2082_Merge_requires_explicit_strict_source_and_all_arguments(string? sourceMode)
    {
        const string rowId = "CP-invariants-antiphon";
        const string project = "tests/Antiphon.Tests";
        const string filter = "/*/*.Invariants/*/*";
        const string className = "Fixture.Invariants.TwoArguments";
        const string firstUid = className + ".1.1.Case(System.Int32).1.1.0";
        const string secondUid = className + ".1.1.Case(System.Int32).2.1.0";
        // Golden MTP TRX GUIDs (the same on 2.2.2 and 2.5.3) for the two TUnit UIDs, from the adapter's GuidFromString.
        const string firstId = "69e49713-3c05-967d-85f7-19bf5384ebb3";
        const string secondId = "7e6e5ade-880f-511c-5a77-6930d2625edf";

        using var fixture = Antiphon.Tests.Scripts.Nightly.NightlyFixture.Create("c2082-merge-case-receipt");
        var receipt = CheckpointReportFixture.CountReport();
        receipt.Source.SourceMode = sourceMode;
        var row = receipt.Rows.Single();
        row.Source.SourceMode = sourceMode;
        row.Id = rowId;
        row.Filter = filter;
        row.Build = "build-1";
        row.Trx = Path.Combine(fixture.Root, "run.trx");
        receipt.Builds = [new ReportBuild { Id = row.Build, Project = project, State = "ok", Slot = "granted", Source = receipt.Source }];
        var reportPath = Path.Combine(fixture.Root, "report.json");
        var requiredPath = Path.Combine(fixture.Root, "required.json");
        await File.WriteAllTextAsync(requiredPath, JsonSerializer.Serialize(new
        {
            sourceSha = receipt.Commit,
            rows = new[] { new { id = rowId, project, filter, uids = new[] { firstUid, secondUid } } },
        }));

        async Task<(int Exit, string Output)> Validate(params string[] testIds)
        {
            row.Executed = row.Passed = testIds.Length;
            row.Line = $"CHECKPOINT {rowId} commit={receipt.Commit} build=ok executed={testIds.Length} passed={testIds.Length} failed=0 skipped=0 dirty=0 source={receipt.Commit} sourceState=clean buildSource=verified trx={row.Trx} slot=granted";
            if (sourceMode is not null) row.Line += " sourceMode=" + sourceMode;
            var definitions = string.Concat(testIds.Select(testId => $"<UnitTest id=\"{testId}\"><TestMethod className=\"{className}\" name=\"Case\" /></UnitTest>"));
            var results = string.Concat(testIds.Select((testId, index) => $"<UnitTestResult testId=\"{testId}\" executionId=\"{index}\" outcome=\"Passed\" />"));
            await File.WriteAllTextAsync(row.Trx, $"""
                <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
                  <Results>{results}</Results>
                  <TestDefinitions>{definitions}</TestDefinitions>
                  <ResultSummary><Counters total="{testIds.Length}" executed="{testIds.Length}" passed="{testIds.Length}" failed="0" notExecuted="0" /></ResultSummary>
                </TestRun>
                """);
            await File.WriteAllTextAsync(reportPath, ReportWriter.JsonText(receipt));
            using var output = new StringWriter();
            var exit = await Antiphon.Checkpoints.Program.RunAsync(
                ["validate", "--evidence", reportPath, "--expected-source-sha", receipt.Commit, "--rows", rowId,
                    "--required-invariant-cases", requiredPath],
                new CheckpointApp.Runtime { RepoRoot = fixture.Root, Output = output });
            return (exit, output.ToString());
        }

        var complete = await Validate(firstId, secondId);
        if (sourceMode != "strict")
        {
            complete.Exit.ShouldBe(2, complete.Output);
            complete.Output.ShouldContain("invariant_case_strict_source_required");
            return;
        }
        complete.Exit.ShouldBe(0, complete.Output);
        var partial = await Validate(firstId);
        partial.Exit.ShouldBe(2, partial.Output);
        partial.Output.ShouldContain(project + "/" + secondUid);
    }

    private const string MigrationRange =
        "ff7cceaf4f65bed039f5b7f11dd726d27e762607^..ff7cceaf4f65bed039f5b7f11dd726d27e762607";

    private const string QuietRange =
        "dcb973d896f1d12776a796b71466977b22737b79^..dcb973d896f1d12776a796b71466977b22737b79";

    // This batch touches the remote deploy scripts and the runner Compose file.
    private const string RemoteScriptsRange =
        "a54a6d4f755fa139b41fd7dc8aef456d3d2c0975^..a54a6d4f755fa139b41fd7dc8aef456d3d2c0975";

    // The CARD-1783 class left in Antiphon.Tests.
    // CARD-1801 D-1: seven of the eight fixed land classes are in Antiphon.Server.LandDelivery.Tests and leave its class
    // row, four at a time in ordinal order, so no row warns at import. The eighth is in Antiphon.Server.LandPublication.Tests.
    private const string TestsFilter =
        "/*/*/(TestTimingOperationLabelTests*)/*";

    // dcb973d8 edits the policy file and Antiphon.Tests sources, selecting the nightly lane (in Antiphon.Tests.Scripts),
    // the lane-category guard, and the fixture cleanup guard.
    private const string ScriptsId = "CP-merge-subset-antiphon.tests.scripts";
    private const string ScriptsProject = "tests/Antiphon.Tests.Scripts";
    private const string QuietScriptsFilter = "/*/*/(LiveLaneRunnerTests*)|(NightlyCoreGoldenTests*)/*";

    // a54a6d4f edits Antiphon.Tests sources, selecting the lane-category and fixture cleanup guards.
    // Its c346 Compose fixture also selects timing-labels; the fixed subset already runs that class.
    private const string RemoteTestsFilter =
        "/*/*/(TestTimingOperationLabelTests*)/*";

    private const string CheckpointsId = "CP-merge-subset-antiphon.tests.checkpoints";
    private const string CheckpointsFilter = "/*/*/(CheckpointReceiptSafetyTests*)/*";

    private const string HostCleanupProject = "tests/Antiphon.HostCleanup.Tests";
    private const string HostCleanupId = "CP-merge-subset-antiphon.hostcleanup.tests";
    private const string HostCleanupFilter = "/*/*/(HostCleanupCheckpointReceiptTests*)/*";

    private const string LandPublicationProject = "tests/Antiphon.Server.LandPublication.Tests";
    private const string LandPublicationId = "CP-merge-subset-antiphon.server.landpublication.tests";
    private const string LandPublicationFilter = "/*/*/(AgentTaskLandNotificationRecoveryTests*)/*";

    private const string ReceiptScanProject = "tests/Antiphon.Server.ReceiptScan.Tests";
    private const string ReceiptScanId = "CP-merge-subset-antiphon.server.receiptscan.tests";
    private const string ReceiptScanFilter = "/*/*/(ReceiptScanDestinationIntegrationTests*)/*";

    private const string LandDeliveryProject = "tests/Antiphon.Server.LandDelivery.Tests";
    private const string Land1Id = "CP-merge-subset-antiphon.server.landdelivery.tests-land-1";
    private const string Land2Id = "CP-merge-subset-antiphon.server.landdelivery.tests-land-2";

    private const string LandFilter1 =
        "/*/*/(AgentTaskLandHeldNotificationTests*)|(AgentTaskLandNotificationParkFollowUpTests*)"
        + "|(AgentTaskLandNotificationPersistenceTests*)|(AgentTaskLandNotificationReconcileLoadTests*)/*";

    private const string LandFilter2 =
        "/*/*/(AgentTaskLandNotificationRescanTests*)"
        + "|(AgentTaskLandReceiptWatermarkSafetyTests*)|(AgentTaskLandReceiptWatermarkTests*)/*";

    // CARD-1801: the A5 pair, the two Linux-only census cases of ReleaseGatePlatformTests.
    private const string CensusPairFilter =
        "/*/*/ReleaseGatePlatformTests/(C1686_LinuxOnlyCensus*)|(LinuxOnlyWindowsExclusionPolicy*)";

    private const string E2EFilter = "/*/*/(ContractSnapshotTests*)/*";

    // CARD-2691: the Linux half of every cut runs the four Antiphon.Tests CARD-2368 companion rows Impact admission
    // requires (RcImpactCredit), one row each with the admission's exact filter, so a broken row is red before Windows.
    private static readonly (string Id, string Filter)[] CutCompanionRows =
    [
        ("CP-cut-companion-C2368_CheckpointOutputReleasesAndReusesSlot", "/*/*/C2368CheckpointSlotLayoutTests/C2368_CheckpointOutputReleasesAndReusesSlot"),
        ("CP-cut-companion-C2368_ReferenceFolderIsATrackedLinuxDefault", "/*/*/C2368CheckpointSlotLayoutTests/C2368_ReferenceFolderIsATrackedLinuxDefault"),
        ("CP-cut-companion-C2368_TrackedReferenceFolderReachesSdk", "/*/*/C2368CheckpointSlotLayoutTests/C2368_TrackedReferenceFolderReachesSdk"),
        ("CP-cut-companion-C495_VersionAdvertisesLandV2", "/*/*/HealthEndpointTests/C495_VersionAdvertisesLandV2"),
    ];

    private const string MessagingFilter = "/*/*/(InboxConversationMigrationTests*)/*";

    // CARD-1795: the E2E fixture keeps the check-interpreter directory in its own workspace, so the
    // CARD-1783 Environment workaround on the E2E row must not come back.
    private const string CheckInterpreterWorkaround =
        "Delegation__CheckInterpreterWorkingDirectory=/tmp/antiphon-merge-e2e-check-interpreter";

    // One TUnit row per selector filters entry: project, exact filter, measured minimum.
    private static readonly (string Id, string Project, string Filter, int Min)[] MergeRows =
    [
        ("CP-merge-subset-tests", "tests/Antiphon.Tests", TestsFilter, MeasuredTestsMin),
        (HostCleanupId, HostCleanupProject, HostCleanupFilter, MeasuredHostCleanupMin),
        (CheckpointsId, "tests/Antiphon.Tests.Checkpoints", CheckpointsFilter, 10),
        (Land1Id, LandDeliveryProject, LandFilter1, MeasuredLand1Min),
        (Land2Id, LandDeliveryProject, LandFilter2, MeasuredLand2Min),
        (LandPublicationId, LandPublicationProject, LandPublicationFilter, MeasuredLandPublicationMin),
        (ReceiptScanId, ReceiptScanProject, ReceiptScanFilter, MeasuredReceiptScanMin),
        ("CP-merge-subset-ReleaseGatePlatformTests", ScriptsProject, CensusPairFilter, 2),
        ("CP-merge-subset-e2e", "tests/Antiphon.E2E", E2EFilter, 5),
        ("CP-merge-subset-messaging", "tests/Antiphon.Messaging.Tests", MessagingFilter, 1),
    ];

    // The fixed Antiphon.Tests class rows executed on server2 Linux (CARD-1801 D-1 counting runs,
    // one leased run each): 44 in 2m02s, 34 in 1m18s and 104 in 4m06s, the 182 of the unsplit row.
    // The first row was counted again when the other land classes moved to Antiphon.Server.LandDelivery.Tests: 34 cases of
    // the three other classes and 49 of AgentTaskLandNotificationRecoveryTests, none of them limited to a platform. Since
    // group 2 the 49 are in Antiphon.Server.LandPublication.Tests, and 23 of the 34, ReceiptScanDestinationIntegrationTests,
    // in Antiphon.Server.ReceiptScan.Tests. Since group 5b 9 of the last 11, HostCleanupCheckpointReceiptTests, are in
    // Antiphon.HostCleanup.Tests.
    private const int MeasuredTestsMin = 34 - 23 - 9;
    private const int MeasuredHostCleanupMin = 9;
    private const int MeasuredLandPublicationMin = 49;
    private const int MeasuredReceiptScanMin = 23;
    private const int MeasuredLand1Min = 34 - 2; // Two historical migration cases retired in 1c645ba190.
    private const int MeasuredLand2Min = 104 - 49; // AgentTaskLandNotificationRecoveryTests has its own row.

    private static readonly string[] FixedClasses =
    [
        "AgentTaskLandHeldNotificationTests",
        "AgentTaskLandNotificationParkFollowUpTests",
        "AgentTaskLandNotificationPersistenceTests",
        "AgentTaskLandNotificationReconcileLoadTests",
        "AgentTaskLandNotificationRecoveryTests",
        "AgentTaskLandNotificationRescanTests",
        "AgentTaskLandReceiptWatermarkSafetyTests",
        "AgentTaskLandReceiptWatermarkTests",
        "CheckpointReceiptSafetyTests",
        "ContractSnapshotTests",
        "HostCleanupCheckpointReceiptTests",
        "ReceiptScanDestinationIntegrationTests",
        "TestTimingOperationLabelTests",
    ];

    private static readonly string[] FixedMethods =
    [
        "ReleaseGatePlatformTests/C1686_LinuxOnlyCensus",
        "ReleaseGatePlatformTests/LinuxOnlyWindowsExclusionPolicy",
    ];

    [Test]
    public async Task merge_process_names_the_fixed_subset_its_checkpoint_row_and_the_cut_gate()
    {
        var root = Root();
        var loop = await File.ReadAllTextAsync(Path.Combine(root, "docs", "orchestration-loop.md"));
        var guide = await File.ReadAllTextAsync(Path.Combine(root, "docs", "testing-and-build.md"));
        AssertDocs(loop, guide);
        // Deleting any of these sentences is the mutant that fails this witness.
        RejectWithout(loop, guide, "independent of what the subjects' reports name");
        RejectWithout(loop, guide, "its own CHECKPOINT row");
        RejectWithout(loop, guide, "before pushing the rc ref");
        RejectWithout(loop, guide, "does not push that ref while the row is red");
        RejectWithout(loop, guide, "CP-merge-subset");
        RejectWithout(loop, guide, TestsFilter);
        RejectWithout(loop, guide, LandFilter1);
        RejectWithout(loop, guide, LandFilter2);
        RejectWithout(loop, guide, LandPublicationFilter);
        RejectWithout(loop, guide, ReceiptScanFilter);
        RejectWithout(loop, guide, "more than four land classes");
        RejectWithout(loop, guide, "fixed high-radius subset");
        // CARD-1801: the table is executed before a land, and a Windows row is owed, never passed on Linux.
        RejectWithout(loop, guide, "runs every impacted-classes row the batch diff selects");
        RejectWithout(loop, guide, "windowsFilters");
        RejectWithout(loop, guide, "owed on the native Windows lane");
        RejectWithout(loop, guide, CensusPairFilter);
    }

    [Test]
    public async Task merge_subset_runs_every_impacted_row_the_batch_diff_selects()
    {
        var root = Root();
        using var remote = await SelectMergeAsync(root, RemoteScriptsRange);
        AssertImpactedRows(remote.RootElement);
        var dropped = remote.RootElement.GetRawText()
            .Replace("CP-merge-subset-antiphon.serverstack.tests", "CP-merge-subset-dropped", StringComparison.Ordinal);
        using (var broken = JsonDocument.Parse(dropped))
            Should.Throw<ShouldAssertException>(() => AssertImpactedRows(broken.RootElement));

        var droppedLane = System.Text.Json.Nodes.JsonNode.Parse(remote.RootElement.GetRawText())!.AsObject();
        var filters = droppedLane["filters"]!.AsArray();
        var guard = filters.Single(row => row!["project"]!.GetValue<string>() == "tests/Antiphon.Tests"
            && row["treenodeFilter"]!.GetValue<string>() == Antiphon.Nightly.NightlyTestsPlan.RepositoryInvariantFilter);
        filters.Remove(guard).ShouldBeTrue();
        using (var brokenLane = JsonDocument.Parse(droppedLane.ToJsonString()))
            Should.Throw<ShouldAssertException>(() => AssertImpactedRows(brokenLane.RootElement));

        var ran = await RunAsync(root, "--merge-subset", "--path", "server/Infrastructure/Git/ServerGitIdentity.cs", "--json");
        ran.Exit.ShouldBe(0, ran.Text);
        using var lane = JsonDocument.Parse(ran.Stdout);
        AssertWindowsLane(lane.RootElement);
        var linuxOnly = lane.RootElement.GetRawText()
            .Replace("CP-merge-windows-tests", "CP-merge-linux-tests", StringComparison.Ordinal);
        using (var broken = JsonDocument.Parse(linuxOnly))
            Should.Throw<ShouldAssertException>(() => AssertWindowsLane(broken.RootElement));
    }

    [Test]
    public async Task windows_checkpoint_filters_keep_siblings_and_leave_linux_only_methods_to_linux()
    {
        // Since the warm checkpoint builds (2026-12-21) AnchoredPathDeleteWitnessTests is the one class a Windows-required
        // checkpoint kind selects that has Linux-only methods (CheckpointConfinementLedgerTests went with the output
        // ledger); SafeDelete.cs selects it through checkpoint-custody-contracts.
        var ran = await RunAsync(Root(), "--merge-subset", "--path",
            "tests/Antiphon.Tests/Checkpoints/InMemoryCheckpointGit.cs,src/Antiphon.HostCleanup/Checkpoints/SafeDelete.cs", "--json");
        ran.Exit.ShouldBe(0, ran.Text);
        using var result = JsonDocument.Parse(ran.Stdout);

        Check("tests/Antiphon.Tests.Checkpoints.Contracts", "AnchoredPathDeleteWitnessTests",
            "native_nonempty_owned_directory_is_left_in_place", "linux_colon_in_a_file_name_stays_deletable",
            "hard_link_sibling_survives_anchored_delete", "ancestor_symlink_to_a_different_inode_is_refused");

        void Check(string project, string type, string sibling, params string[] linuxOnly)
        {
            foreach (var lane in new[] { "filters", "windowsFilters" })
            {
#pragma warning disable TPEXP // Use the same MTP matcher as HistoricalCheckpointCaseSelectionTests.
                var filters = result.RootElement.GetProperty(lane).EnumerateArray()
                    .Where(row => row.GetProperty("project").GetString() == project)
                    .Select(row => (TreeNodeFilter)Activator.CreateInstance(typeof(TreeNodeFilter),
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, binder: null,
                        [row.GetProperty("treenodeFilter").GetString()], culture: null)!).ToArray();
                bool Selected(string method) => filters.Any(filter => filter.MatchesFilter(
                    $"/{Path.GetFileName(project)}/Antiphon.Tests.Checkpoints/{type}/{method}", new PropertyBag()));
#pragma warning restore TPEXP
                Selected(sibling).ShouldBeTrue(lane + " " + sibling);
                foreach (var method in linuxOnly)
                    Selected(method).ShouldBe(lane == "filters", lane + " " + method);
            }
        }
    }

    [Test]
    public async Task merge_subset_without_a_migration_is_exactly_the_fixed_classes()
    {
        var root = Root();
        var alone = await SelectMergeAsync(root);
        AssertFixed(alone.RootElement);
        var quiet = await SelectMergeAsync(root, QuietRange);
        AssertQuiet(quiet.RootElement);

        var mutant = alone.RootElement.GetRawText()
            .Replace("HostCleanupCheckpointReceiptTests", "MissingMergeSubsetTests", StringComparison.Ordinal);
        using var broken = JsonDocument.Parse(mutant);
        Should.Throw<ShouldAssertException>(() => AssertFixed(broken.RootElement));

        var quietMutant = quiet.RootElement.GetRawText()
            .Replace("LiveLaneRunnerTests", "MissingLiveLaneTests", StringComparison.Ordinal);
        quietMutant.ShouldNotBe(quiet.RootElement.GetRawText());
        using var brokenQuiet = JsonDocument.Parse(quietMutant);
        Should.Throw<ShouldAssertException>(() => AssertQuiet(brokenQuiet.RootElement));
    }

    [Test]
    public async Task merge_subset_appends_the_downgrade_selector_when_migrations_change()
    {
        var root = Root();
        var selected = await SelectMergeAsync(root, MigrationRange);
        AssertDowngrade(selected.RootElement);

        var mutant = selected.RootElement.GetRawText()
            .Replace("RunnerDefaultMigrationTests", "MissingDowngradeCallerTests", StringComparison.Ordinal);
        using var broken = JsonDocument.Parse(mutant);
        Should.Throw<ShouldAssertException>(() => AssertDowngrade(broken.RootElement));

        // A fifth land class in one row is the import warning of CARD-1801 D-1.
        var joined = selected.RootElement.GetRawText().Replace(
            "(AgentTaskLandNotificationReconcileLoadTests*)",
            "(AgentTaskLandNotificationReconcileLoadTests*)|(LandJoinedATests*)",
            StringComparison.Ordinal);
        using var crowded = JsonDocument.Parse(joined);
        Should.Throw<ShouldAssertException>(() => AssertLandRowsSplit(crowded.RootElement));
    }

    [Test]
    public async Task merge_process_rows_import_as_one_test_row_per_project_with_minimums()
    {
        var root = Root();
        var loop = await File.ReadAllTextAsync(Path.Combine(root, "docs", "orchestration-loop.md"));
        var table = MergeTable(loop);
        AssertRows(table);

        // A command row runs no tests, and a missing minimum hides zero executed tests.
        var command = table.Replace(
            "| `" + TestsFilter.Replace("|", "\\|", StringComparison.Ordinal) + "` |",
            "| scripts/antiphon impacted-classes --merge-subset --range <base>..<tip> --json |",
            StringComparison.Ordinal);
        command.ShouldNotBe(table);
        Should.Throw<ShouldAssertException>(() => AssertRows(command));
        var noMin = table.Replace("| 0 failed | 5 |", "| 0 failed | n/a |", StringComparison.Ordinal);
        noMin.ShouldNotBe(table);
        Should.Throw<ShouldAssertException>(() => AssertRows(noMin));
        var dropped = string.Join('\n', table.Split('\n')
            .Where(line => !line.Contains("CP-merge-subset-messaging", StringComparison.Ordinal)));
        dropped.ShouldNotBe(table);
        Should.Throw<ShouldAssertException>(() => AssertRows(dropped));
        var e2eRow = table.Split('\n').Single(line => line.Contains("| CP-merge-subset-e2e |", StringComparison.Ordinal));
        e2eRow.ShouldEndWith("| false | n/a |");
        var withEnvironment = table.Replace(
            e2eRow,
            e2eRow[..^"| n/a |".Length] + "| " + CheckInterpreterWorkaround + " |",
            StringComparison.Ordinal);
        withEnvironment.ShouldNotBe(table);
        Should.Throw<ShouldAssertException>(() => AssertRows(withEnvironment));
    }

    [Test]
    public async Task merge_subset_text_mode_prints_every_filter()
    {
        var root = Root();
        using var json = await SelectMergeAsync(root, MigrationRange);
        var ran = await RunAsync(root, "--merge-subset", "--range", MigrationRange);
        ran.Exit.ShouldBe(0, ran.Text);
        AssertTextFilters(ran.Stdout, json.RootElement);

        var mutant = ran.Stdout.Replace("filter=tests/Antiphon.E2E " + E2EFilter, "", StringComparison.Ordinal);
        mutant.ShouldNotBe(ran.Stdout);
        Should.Throw<ShouldAssertException>(() => AssertTextFilters(mutant, json.RootElement));
    }

    private static string MergeTable(string loop)
    {
        var start = loop.IndexOf("### Merge process (CARD-1783)", StringComparison.Ordinal);
        start.ShouldBeGreaterThanOrEqualTo(0);
        var end = loop.IndexOf("\n### ", start + 1, StringComparison.Ordinal);
        var section = end < 0 ? loop[start..] : loop[start..end];
        var lines = section.Replace("\r\n", "\n").Split('\n').Where(line => line.TrimStart().StartsWith('|'));
        return string.Join('\n', lines);
    }

    private static void AssertRows(string table)
    {
        var imported = PlanTableImporter.ImportMarkdown("### Checkpoints\n\n" + table + "\n", "merge-process", isWindows: false);
        imported.ExitCode.ShouldBe(ExitCodes.Green, imported.Error);
        // CARD-1801 D-1: a land row of more than four land classes warns; the documented rows import clean.
        imported.Warnings.ShouldBeEmpty(string.Join("; ", imported.Warnings));
        var manifest = imported.Manifest.ShouldNotBeNull();
        manifest.Checkpoints.Count.ShouldBe(MergeRows.Length);
        foreach (var expected in MergeRows)
        {
            var row = manifest.Checkpoints.SingleOrDefault(item => item.Id == expected.Id)
                ?? throw new ShouldAssertException("missing " + expected.Id);
            row.IsCommand.ShouldBeFalse(expected.Id);
            row.Filter.ShouldBe(expected.Filter, expected.Id);
            row.MinExecuted.ShouldBe(expected.Min, expected.Id);
            row.Group.ShouldBe("merge-high-radius", expected.Id);
            // Operator, 2026-12-23: Linux runs two Merge rows at a time.
            row.Serial.ShouldBeFalse(expected.Id);
            var environment = row.Environment.Select(pair => pair.Key + "=" + pair.Value).ToArray();
            environment.ShouldBeEmpty(expected.Id);
            manifest.Builds.Single(build => build.Id == row.Build).Project.ShouldBe(expected.Project, expected.Id);
        }
    }

    private static void AssertTextFilters(string stdout, JsonElement root)
    {
        var lines = stdout.Replace("\r\n", "\n").Split('\n');
        var filters = root.GetProperty("filters").EnumerateArray().ToList();
        // CARD-2082 follow-up: the invariant project adds an invariant row and the migration range selects the
        // persistence model checks in Antiphon.Server.Persistence.Tests. The migrations derive pattern skips
        // MigrateAsync(<token>) calls, so AgentTuiSecretMigratorTests (a data migrator, not EF) adds no ordinary
        // Tui row. NativeLinuxPolicyWitnessTests is linked into Tests.Tui and Tests.Scripts, so each adds one
        // CP-invariants row. Ids drops those rows, so they do not change the count of the ordinary rows.
        // Fifteen rows: e2e, host cleanup, messaging, migrations, agenttui, persistence, runner capacity, land-1, land-2, land
        // publication, receipt scan, tests, scripts, checkpoints and the census pair (scripts: the selector tests moved to
        // Antiphon.Tests.Scripts). The classes whose migration code the squash removed left the migrations row, so no
        // land-3 row follows.
        // AgentTuiSecretMigrationPolicyTests moved to Antiphon.Server.AgentTui.Tests (1d79767914, 2026-12-20), so the
        // range's AgentTui selection is its own project row instead of joining the tests row.
        Ids(root, "filters").Count.ShouldBe(19); // Plus the four CARD-2691 cut companion rows.
        filters.Count(row => row.GetProperty("project").GetString() == "tests/Antiphon.Tests.Tui"
            && row.GetProperty("id").GetString()!.StartsWith("CP-invariants-", StringComparison.Ordinal)).ShouldBe(1);
        filters.Count(row => row.GetProperty("project").GetString() == "tests/Antiphon.Tests.Scripts"
            && row.GetProperty("id").GetString()!.StartsWith("CP-invariants-", StringComparison.Ordinal)).ShouldBe(1);
        filters.Count(row => row.GetProperty("project").GetString() == "tests/Antiphon.Tests.Tui"
            && !row.GetProperty("id").GetString()!.StartsWith("CP-invariants-", StringComparison.Ordinal)).ShouldBe(0);
        filters.Count(row => row.GetProperty("project").GetString() == "tests/Antiphon.Server.AgentTui.Tests").ShouldBe(1);
        filters.Count(row => row.GetProperty("project").GetString() == "tests/Antiphon.Migrations.Tests").ShouldBe(1);
        foreach (var row in filters)
            lines.ShouldContain("filter=" + row.GetProperty("project").GetString() + " " + row.GetProperty("treenodeFilter").GetString());
        foreach (var row in root.GetProperty("windowsFilters").EnumerateArray())
            lines.ShouldContain("windowsFilter=" + row.GetProperty("project").GetString() + " " + row.GetProperty("treenodeFilter").GetString());
    }

    private static void AssertDocs(string loop, string guide)
    {
        loop.ShouldContain("### Merge process (CARD-1783)", Case.Sensitive);
        loop.ShouldContain("independent of what the subjects' reports name", Case.Sensitive);
        loop.ShouldContain("its own CHECKPOINT row", Case.Sensitive);
        loop.ShouldContain("Cut the new rc line", Case.Sensitive);
        loop.ShouldContain("before pushing the rc ref", Case.Sensitive);
        loop.ShouldContain("does not push that ref while the row is red", Case.Sensitive);
        loop.ShouldContain("server/Migrations/**", Case.Sensitive);
        loop.ShouldContain("scripts/antiphon impacted-classes --merge-subset --range <base>..<tip> --json", Case.Sensitive);
        loop.ShouldContain("CP-merge-subset", Case.Sensitive);
        loop.ShouldContain("merge-high-radius", Case.Sensitive);
        loop.ShouldContain(TestsFilter, Case.Sensitive);
        loop.ShouldContain(HostCleanupFilter, Case.Sensitive);
        loop.ShouldContain(LandFilter1, Case.Sensitive);
        loop.ShouldContain(LandFilter2, Case.Sensitive);
        loop.ShouldContain(LandPublicationFilter, Case.Sensitive);
        loop.ShouldContain(ReceiptScanFilter, Case.Sensitive);
        loop.ShouldContain("more than four land classes", Case.Sensitive);
        loop.ShouldContain(E2EFilter, Case.Sensitive);
        foreach (var name in FixedClasses)
            loop.ShouldContain(name, Case.Sensitive, name);
        loop.ShouldContain("runs every impacted-classes row the batch diff selects", Case.Sensitive);
        loop.ShouldContain("windowsFilters", Case.Sensitive);
        loop.ShouldContain("owed on the native Windows lane", Case.Sensitive);
        loop.ShouldContain(CensusPairFilter, Case.Sensitive);
        loop.ShouldContain("CP-cut-companion-", Case.Sensitive);

        guide.ShouldContain("A Merge batch appends the union", Case.Sensitive);
        guide.ShouldContain("fixed high-radius subset", Case.Sensitive);
        guide.ShouldContain("scripts/antiphon impacted-classes --merge-subset", Case.Sensitive);
    }

    private static void AssertFixed(JsonElement root)
    {
        root.GetProperty("mode").GetString().ShouldBe("merge-subset");
        root.GetProperty("migrations").GetBoolean().ShouldBeFalse();
        Names(root, "fixedClasses").ShouldBe(FixedClasses, ignoreOrder: false);
        Names(root, "fixedMethods").ShouldBe(FixedMethods, ignoreOrder: false);
        Names(root, "classes").ShouldBe(
            FixedClasses.Append("ReleaseGatePlatformTests").Order(StringComparer.Ordinal).ToArray(), ignoreOrder: false);
        Ids(root, "filters").ShouldBe(
            [
                "CP-merge-subset-e2e", HostCleanupId, Land1Id, Land2Id, LandPublicationId, ReceiptScanId, "CP-merge-subset-tests",
                CheckpointsId, "CP-merge-subset-ReleaseGatePlatformTests",
                .. CutCompanionRows.Select(row => row.Id),
            ],
            ignoreOrder: false);
        AssertCutCompanions(root);
        Filter(root, "CP-merge-subset-tests").ShouldBe(TestsFilter);
        Project(root, HostCleanupId).ShouldBe(HostCleanupProject);
        Filter(root, HostCleanupId).ShouldBe(HostCleanupFilter);
        Project(root, CheckpointsId).ShouldBe("tests/Antiphon.Tests.Checkpoints");
        Filter(root, CheckpointsId).ShouldBe(CheckpointsFilter);
        Project(root, Land1Id).ShouldBe(LandDeliveryProject);
        Filter(root, Land1Id).ShouldBe(LandFilter1);
        Filter(root, Land2Id).ShouldBe(LandFilter2);
        Project(root, LandPublicationId).ShouldBe(LandPublicationProject);
        Filter(root, LandPublicationId).ShouldBe(LandPublicationFilter);
        Project(root, ReceiptScanId).ShouldBe(ReceiptScanProject);
        Filter(root, ReceiptScanId).ShouldBe(ReceiptScanFilter);
        Filter(root, "CP-merge-subset-ReleaseGatePlatformTests").ShouldBe(CensusPairFilter);
        Filter(root, "CP-merge-subset-e2e").ShouldBe(E2EFilter);
        Project(root, "CP-merge-subset-ReleaseGatePlatformTests").ShouldBe(ScriptsProject);
        Ids(root, "windowsFilters").ShouldBeEmpty();
    }

    private static void AssertQuiet(JsonElement root)
    {
        root.GetProperty("mode").GetString().ShouldBe("merge-subset");
        root.GetProperty("migrations").GetBoolean().ShouldBeFalse();
        Names(root, "kinds").ShouldBe(
            [
                "linux-only-policy", "nightly-live-lane", "solution-test-project-membership",
                "test-fixture-cleanup", "test-lane-category", "timing-labels",
            ],
            ignoreOrder: false);
        Names(root, "fixedClasses").ShouldBe(FixedClasses, ignoreOrder: false);
        Names(root, "fixedMethods").ShouldBe(FixedMethods, ignoreOrder: false);
        Names(root, "classes").ShouldBe(
            FixedClasses
                .Append("LiveLaneRunnerTests")
                .Append("NightlyCoreGoldenTests")
                .Append("ReleaseGatePlatformTests")
                .Append("TestFixtureCleanupGuardTests")
                .Append("TestLaneCategoryGuardTests")
                .Append("TestProjectSolutionMembershipTests")
                .Order(StringComparer.Ordinal)
                .ToArray(),
            ignoreOrder: false);
        Ids(root, "filters").ShouldBe(
            [
                "CP-merge-subset-e2e", HostCleanupId, Land1Id, Land2Id, LandPublicationId, ReceiptScanId, "CP-merge-subset-tests",
                CheckpointsId, ScriptsId, "CP-merge-subset-ReleaseGatePlatformTests",
                .. CutCompanionRows.Select(row => row.Id),
            ],
            ignoreOrder: false);
        AssertCutCompanions(root);
        Filter(root, "CP-merge-subset-tests").ShouldBe(TestsFilter);
        Project(root, HostCleanupId).ShouldBe(HostCleanupProject);
        Filter(root, HostCleanupId).ShouldBe(HostCleanupFilter);
        Project(root, ScriptsId).ShouldBe(ScriptsProject);
        Filter(root, ScriptsId).ShouldBe(QuietScriptsFilter);
        Project(root, CheckpointsId).ShouldBe("tests/Antiphon.Tests.Checkpoints");
        Filter(root, CheckpointsId).ShouldBe(CheckpointsFilter);
        Project(root, Land1Id).ShouldBe(LandDeliveryProject);
        Filter(root, Land1Id).ShouldBe(LandFilter1);
        Filter(root, Land2Id).ShouldBe(LandFilter2);
        Project(root, LandPublicationId).ShouldBe(LandPublicationProject);
        Filter(root, LandPublicationId).ShouldBe(LandPublicationFilter);
        Project(root, ReceiptScanId).ShouldBe(ReceiptScanProject);
        Filter(root, ReceiptScanId).ShouldBe(ReceiptScanFilter);
        Filter(root, "CP-merge-subset-ReleaseGatePlatformTests").ShouldBe(CensusPairFilter);
        Filter(root, "CP-merge-subset-e2e").ShouldBe(E2EFilter);
        Ids(root, "windowsFilters").ShouldBeEmpty();
    }

    private static void AssertDowngrade(JsonElement root)
    {
        root.GetProperty("mode").GetString().ShouldBe("merge-subset");
        root.GetProperty("migrations").GetBoolean().ShouldBeTrue();
        var classes = Names(root, "classes");
        foreach (var name in FixedClasses)
            classes.ShouldContain(name);
        classes.ShouldContain("WholeMigrationHistoryTests");
        classes.ShouldContain("MigrationWindowGuardTests");
        classes.ShouldContain("RunnerDefaultMigrationTests");
        classes.Count.ShouldBeGreaterThan(FixedClasses.Length);
        Filter(root, "CP-merge-subset-tests").ShouldContain("(TestTimingOperationLabelTests*)", Case.Sensitive);
        Filter(root, HostCleanupId).ShouldContain("(HostCleanupCheckpointReceiptTests*)", Case.Sensitive);
        Filter(root, "CP-merge-subset-antiphon.server.runnercapacity.tests").ShouldBe("/*/*/(RunnerDefaultMigrationTests*)/*");
        Filter(root, "CP-merge-subset-e2e").ShouldContain("(ContractSnapshotTests*)", Case.Sensitive);
        Filter(root, "CP-merge-subset-ReleaseGatePlatformTests").ShouldBe(CensusPairFilter);
        // A batch land class starts a new row; the fixed land rows keep their filters and floors.
        Project(root, CheckpointsId).ShouldBe("tests/Antiphon.Tests.Checkpoints");
        Filter(root, CheckpointsId).ShouldBe(CheckpointsFilter);
        Project(root, Land1Id).ShouldBe(LandDeliveryProject);
        Filter(root, Land1Id).ShouldBe(LandFilter1);
        Filter(root, Land2Id).ShouldBe(LandFilter2);
        AssertLandRowsSplit(root);
        AssertCutCompanions(root);
    }

    private static void AssertCutCompanions(JsonElement root)
    {
        foreach (var (id, filter) in CutCompanionRows)
        {
            Filter(root, id).ShouldBe(filter, id);
            Project(root, id).ShouldBe("tests/Antiphon.Tests", id);
        }
    }

    // The importer counts a filter class name containing "Land"; more than four in one row warns.
    private static void AssertLandRowsSplit(JsonElement root)
    {
        foreach (var row in root.GetProperty("filters").EnumerateArray())
        {
            var filter = row.GetProperty("treenodeFilter").GetString() ?? "";
            var names = filter.Split('(', ')', '|', '/').Where(name => name.Contains("Land", StringComparison.Ordinal));
            names.Count().ShouldBeLessThanOrEqualTo(4, filter);
        }
    }

    private static void AssertImpactedRows(JsonElement root)
    {
        Names(root, "kinds").ShouldBe(
            ["remote-scripts", "runner-compose-remote-scripts", "test-fixture-cleanup", "test-lane-category", "timing-labels"],
            ignoreOrder: false);
        Filter(root, "CP-merge-subset-tests").ShouldBe(RemoteTestsFilter);
        root.GetProperty("filters").EnumerateArray().ShouldContain(row =>
            row.GetProperty("project").GetString() == "tests/Antiphon.Tests"
            && row.GetProperty("treenodeFilter").GetString() == Antiphon.Nightly.NightlyTestsPlan.RepositoryInvariantFilter);
        const string serverStack = "CP-merge-subset-antiphon.serverstack.tests";
        Filter(root, serverStack).ShouldContain("(RemoteScriptContractTests*)", Case.Sensitive);
        Project(root, serverStack).ShouldBe("tests/Antiphon.ServerStack.Tests");
    }

    private static void AssertWindowsLane(JsonElement root)
    {
        Names(root, "kinds").ShouldContain("server-image-push-credentials");
        Filter(root, "CP-merge-subset-tests").ShouldContain("(ServerImagePushCredentialTests*)", Case.Sensitive);
        root.GetProperty("windowsFilters").GetArrayLength().ShouldBe(1);
        Filter(root, "CP-merge-windows-tests", "windowsFilters").ShouldBe("/*/*/(ServerImagePushCredentialTests*)/*");
        Project(root, "CP-merge-windows-tests", "windowsFilters").ShouldBe("tests/Antiphon.Tests");
    }

    private static void RejectWithout(string loop, string guide, string sentence)
    {
        var mutantLoop = loop.Replace(sentence, "", StringComparison.Ordinal);
        var mutantGuide = guide.Replace(sentence, "", StringComparison.Ordinal);
        (mutantLoop != loop || mutantGuide != guide).ShouldBeTrue(sentence);
        Should.Throw<ShouldAssertException>(() => AssertDocs(mutantLoop, mutantGuide));
    }

    private static string Filter(JsonElement root, string id, string property = "filters") =>
        Row(root, id, property).GetProperty("treenodeFilter").GetString() ?? "";

    private static string Project(JsonElement root, string id, string property = "filters") =>
        Row(root, id, property).GetProperty("project").GetString() ?? "";

    private static JsonElement Row(JsonElement root, string id, string property)
    {
        foreach (var row in root.GetProperty(property).EnumerateArray())
        {
            if (row.TryGetProperty("id", out var rowId) && rowId.GetString() == id)
                return row;
        }

        throw new ShouldAssertException("missing " + property + " row " + id);
    }

    private static List<string> Ids(JsonElement root, string property) =>
        root.GetProperty(property).EnumerateArray()
            .Select(row => row.TryGetProperty("id", out var id) ? id.GetString() ?? "" : "")
            .Where(id => !id.StartsWith("CP-invariants-", StringComparison.Ordinal))
            .ToList();

    private static List<string> Names(JsonElement root, string property) =>
        root.GetProperty(property).EnumerateArray().Select(row => row.GetString() ?? "").ToList();

    private static async Task<JsonDocument> SelectMergeAsync(string root, string? range = null)
    {
        var args = new List<string> { "--merge-subset", "--json" };
        if (range is not null)
        {
            args.Add("--range");
            args.Add(range);
        }

        var ran = await RunAsync(root, args.ToArray());
        ran.Exit.ShouldBe(0, range + " " + ran.Text);
        return JsonDocument.Parse(ran.Stdout);
    }

    // The selector in this process, the checkout root as its source root (the command line of impacted-classes).
    private static Task<(int Exit, string Stdout, string Text)> RunAsync(string root, params string[] args) =>
        ImpactedClassesRun.SelectAsync(root, args);

    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Antiphon.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("Antiphon.sln was not found.");
    }
}
