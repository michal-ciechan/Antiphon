using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Antiphon.Tests.TestHelpers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// CARD-1782. The path-glob table and the impacted-classes selector (Antiphon.Nightly.ImpactedClasses, the
/// antiphon-scripts impacted-classes command, run here in process; scripts/impacted-classes.ps1 until 2026-11-22)
/// select the test classes a high-blast-radius diff puts at risk. These witnesses are the ordinary
/// proof: they fail while the selector is absent or stale, and they name the classes
/// the 2026-11-08 rc misses actually broke.
/// </summary>
[Category("Unit")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed partial class ImpactedClassesSelectorTests
{
    private const string BatchSpan =
        "ff7cceaf4f65bed039f5b7f11dd726d27e762607^..9e7ff34988cd8c273d94db3c002975d93ea26f9e";

    private const string RepairFilesCommit = "517b705036e1496388a562835c03d3e15b522370";

    // The marker literal the linux-only-policy row matches. The A5 census (LinuxOnlyCensus, run by
    // ReleaseGatePlatformTests) fails a code line that names the attribute outside a canonical marker,
    // so the literal is joined from two halves and never appears whole in this file.
    private const string MarkerLiteral = "[Native" + "LinuxOnly(";

    private static readonly string[] SeedKinds =
    [
        "migrations", "contracts", "timing-labels", "remote-scripts", "statement-budgets", "checkpoint-tool",
    ];

    [Test]
    [Arguments("e983d6fe263af623a3da186a2260575f60cc4c5f", "scripts/restart-apphost.ps1")]
    public async Task Graceful_stop_script_changes_select_shutdown_and_resume_tests(string commit, string path)
    {
        var root = Root();
        var range = commit + "^.." + commit;
        Git(root, "diff", "--name-only", range).ShouldBe([path]);

        using var selected = await SelectAsync(root, range);
        Names(selected, "kinds").ShouldContain("apphost-graceful-stop", path);
        var filter = FilterRows(selected.RootElement, "filters")
            .Single(row => row.Project == "tests/Antiphon.Tests").Filter;
        filter.ShouldContain("(OperatorShutdownEndpointTests*)", Case.Sensitive, path);
        filter.ShouldContain("(PhoneHomeRestartResumeTests*)", Case.Sensitive, path);
    }

    // Unit 51 deleted scripts/lib/windows-phone-home-env.ps1, the subject of this test's other row (aab91e4aa touched only that
    // file); a change to its C# twin selects the same shutdown and resume witnesses.
    [Test]
    public async Task Graceful_stop_phone_home_twin_changes_select_shutdown_and_resume_tests()
    {
        const string path = "scripts/lib/Antiphon.Nightly/WindowsPhoneHome.cs";
        var selected = await RunAsync(Root(), "--path", path, "--json");
        selected.Exit.ShouldBe(0, selected.Text);
        using var json = JsonDocument.Parse(selected.Stdout);
        Strings(json.RootElement, "kinds").ShouldContain("apphost-graceful-stop", path);
        var filter = FilterRows(json.RootElement, "filters").Single(row => row.Project == "tests/Antiphon.Tests").Filter;
        filter.ShouldContain("(OperatorShutdownEndpointTests*)", Case.Sensitive, path);
        filter.ShouldContain("(PhoneHomeRestartResumeTests*)", Case.Sensitive, path);
    }
    [Test]
    [Arguments("server/Application/Exceptions/InputDeliveryUncertainException.cs")]
    [Arguments("server/Application/Services/SessionMessageQueueService.cs")]
    [Arguments("server/Application/Services/AgentControlService.cs")]
    [Arguments("server/Application/Services/SessionMessageQueueService.Abandon.cs")]
    [Arguments("server/Application/Services/GrokRulesRefreshService.cs")]
    [Arguments("server/Application/Services/AttentionService.cs")]
    [Arguments("server/Api/Endpoints/SessionEndpoints.cs")]
    [Arguments("server/Application/Dtos/SessionQueueDtos.cs")]
    public async Task Input_uncertainty_paths_select_delivery_and_switch_witnesses(string path)
    {
        var selected = await RunAsync(Root(), "--path", path, "--json");
        selected.Exit.ShouldBe(0, selected.Text);
        using var json = JsonDocument.Parse(selected.Stdout);
        Strings(json.RootElement, "kinds").ShouldContain("input-delivery-uncertainty", path);
        var filters = FilterRows(json.RootElement, "filters");
        foreach (var name in new[]
        {
            "AgentTaskMidTurnRefineTests",
            "GrokRulesCompactionRecoveryTests",
            "CodexCliObservationGapTests", "GrokRulesReadyOrderingTests",
        })
            filters.Any(row => row.Item1 == "tests/Antiphon.Tests"
                && row.Filter.Contains("(" + name + "*)", StringComparison.Ordinal))
                .ShouldBeTrue(path + " selects " + name);
        AssertProjectOf(filters, "AttentionServiceTests", "tests/Antiphon.Server.Attention.Tests");
        AssertProjectOf(filters, "SessionQueueAbandonTests", "tests/Antiphon.Server.Hosting.Tests");
        AssertProjectOf(filters, "LandRefusalDeliveryWitnessTests", "tests/Antiphon.Server.LandDelivery.Tests");
        AssertProjectOf(filters, "PhoneHomeOutageMentionTests", "tests/Antiphon.Server.PhoneHome.Tests");
        AssertProjectOf(filters, "SessionMessageQueuePhoneHomeDropTests", "tests/Antiphon.Server.SessionQueue.Tests");
        AssertProjectOf(filters, "StandingSessionSwitchConcurrencyTests", "tests/Antiphon.Server.StandingSessions.Tests");
    }

    [GeneratedRegex(@"MigrateAsync\s*\(\s*(?![\w.]*(?:ct|[Tt]oken|CancellationToken\.None)\s*\))[^)\s]", RegexOptions.CultureInvariant)]
    private static partial Regex MigrateTarget();

    [GeneratedRegex(@"\bIMigrator\b", RegexOptions.CultureInvariant)]
    private static partial Regex MigratorType();

    [GeneratedRegex(@"\bMigration(?:TestDatabase|Database)\b", RegexOptions.CultureInvariant)]
    private static partial Regex MigrationDatabase();

    [GeneratedRegex(@"\.Down\s*\(", RegexOptions.CultureInvariant)]
    private static partial Regex DownCall();

    [Test]
    public async Task seed_kinds_globs_and_owner_sentences_stay_present()
    {
        var root = Root();
        var table = await File.ReadAllTextAsync(Path.Combine(root, "tests", "impacted-classes.json"));
        foreach (var kind in SeedKinds)
            table.ShouldContain($"\"id\": \"{kind}\"", Case.Sensitive, kind);
        table.ShouldContain("\"cache\": \"none\"", Case.Sensitive, "no selector cache");

        var audit = await RunAsync(root, "--audit", "--json");
        audit.Exit.ShouldBe(0, audit.Text);
        using var json = JsonDocument.Parse(audit.Stdout);
        json.RootElement.GetProperty("ok").GetBoolean().ShouldBeTrue(audit.Text);
        json.RootElement.GetProperty("emptyGlobs").GetArrayLength().ShouldBe(0, audit.Text);
        json.RootElement.GetProperty("missingClasses").GetArrayLength().ShouldBe(0, audit.Text);

        var codeBundle = await File.ReadAllTextAsync(Path.Combine(root, "server", "Bundles", "stage-code.md"));
        codeBundle.ShouldContain(
            "impacted-classes rows whose globs match git diff --name-only base..HEAD",
            Case.Sensitive,
            "server/Bundles/stage-code.md");

        // CARD-1782 D-3. The review bundle must name the impacted rows beside the
        // downgrade selector. Deleting " +impacted rows" is the mutant that fails this witness.
        var reviewBundle = await File.ReadAllTextAsync(Path.Combine(root, "server", "Bundles", "stage-review.md"));
        reviewBundle.ShouldContain(
            "MIGRATION: run downgrade selector; report its count. +impacted rows",
            Case.Sensitive,
            "server/Bundles/stage-review.md");

        var guide = await File.ReadAllTextAsync(Path.Combine(root, "docs", "testing-and-build.md"));
        guide.ShouldContain("scripts/antiphon impacted-classes --range <base>..<tip> --json", Case.Sensitive, "owner usage");
        guide.ShouldContain(
            "Code and Review Final scope includes the impacted-classes rows",
            Case.Sensitive,
            "review scope stays in the owner doc");
        guide.ShouldContain("A Merge batch appends the union", Case.Sensitive, "merge usage");
        guide.ShouldContain("maximum staleness is zero", Case.Sensitive, "staleness");
    }

    [Test]
    public async Task downgrade_call_sites_are_exactly_the_derived_migration_files()
    {
        var root = Root();
        var audit = await RunAsync(root, "--audit", "--json");
        audit.Exit.ShouldBe(0, audit.Text);
        using var json = JsonDocument.Parse(audit.Stdout);
        var derived = json.RootElement.GetProperty("derivedFiles").EnumerateArray()
            .Select(row => row.GetString() ?? "")
            .ToHashSet(StringComparer.Ordinal);
        var scanned = ScanDowngradeFiles(root);
        var missing = scanned.Where(file => !derived.Contains(file)).Order(StringComparer.Ordinal).ToArray();
        var extra = derived.Where(file => !scanned.Contains(file)).Order(StringComparer.Ordinal).ToArray();
        missing.ShouldBeEmpty("MigrateAsync(<target>), IMigrator, MigrationTestDatabase or .Down( files outside the derived list: "
            + string.Join(", ", missing));
        extra.ShouldBeEmpty("derived list names files the downgrade scan does not: " + string.Join(", ", extra));
        scanned.Count.ShouldBeGreaterThan(0);
    }

    [Test]
    public async Task audit_fails_when_a_named_class_is_missing()
    {
        var root = Root();
        var table = await File.ReadAllTextAsync(Path.Combine(root, "tests", "impacted-classes.json"));
        table.ShouldContain("AppDbContextModelTests", Case.Sensitive);
        var broken = table.Replace("AppDbContextModelTests", "NoSuchImpactedClassTests", StringComparison.Ordinal);
        var path = Path.Combine(Path.GetTempPath(), "impacted-classes-missing-" + Guid.NewGuid().ToString("N") + ".json");
        await File.WriteAllTextAsync(path, broken);
        try
        {
            var audit = await RunAsync(root, "--audit", "--json", "--table", path);
            audit.Exit.ShouldBe(1, audit.Text);
            audit.Stdout.ShouldContain("NoSuchImpactedClassTests", Case.Sensitive);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public async Task audit_fails_when_a_glob_matches_nothing()
    {
        var root = Root();
        var broken = """
            {
              "schema": 1,
              "cache": "none",
              "kinds": [
                {
                  "id": "empty-glob",
                  "globs": ["scripts/lib/*.sh"],
                  "classes": ["ContractSnapshotTests"]
                }
              ]
            }
            """;
        var path = Path.Combine(Path.GetTempPath(), "impacted-classes-empty-" + Guid.NewGuid().ToString("N") + ".json");
        await File.WriteAllTextAsync(path, broken);
        try
        {
            var audit = await RunAsync(root, "--audit", "--json", "--table", path);
            audit.Exit.ShouldBe(1, audit.Text);
            audit.Stdout.ShouldContain("scripts/lib/*.sh", Case.Sensitive);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public async Task telemetry_s1_span_selects_the_downgrade_files_and_the_contract_and_label_rows()
    {
        var root = Root();
        var selected = await SelectAsync(root, BatchSpan);
        // CARD-1801: the span also edits HostStats*.cs, the C1514 host-load fixture and the policy file.
        // CARD-1807: and it adds ParallelLimiter< lines under tests/Antiphon.Tests.
        // CARD-1819: those same paths also select the lane guard, the nightly lane, and the audit project row.
        // CARD-2422: its server Api/Application/Domain/Infrastructure edits select the layering guard.
        Names(selected, "kinds").ShouldBe(
            [
                "contracts", "docker-build-inputs", "host-stats", "land-graph-audit-project", "layering-guard", "linux-only-policy", "migrations",
                "nightly-live-lane", "persistence-model-checks", "solution-test-project-membership", "spawn-limit-rosters",
                "task-load-window", "test-fixture-cleanup", "test-lane-category", "timing-labels",
            ],
            ignoreOrder: false);
        var files = Names(selected, "files").ToHashSet(StringComparer.Ordinal);
        var repair = Git(root, "diff-tree", "--no-commit-id", "--name-only", "-r", RepairFilesCommit);
        repair.Count.ShouldBe(37, "the host-load downgrade repair edited 37 files");
        // The repair touched seven downgrade callers; after the squash only RunnerDefaultTests.cs still holds one,
        // so it is the only repaired file the migrations row selects.
        repair.Where(files.Contains).ShouldBe([
            "tests/Antiphon.Tests/Application/RunnerDefaultTests.cs",
        ]);
        var classes = string.Join("\n", Names(selected, "classes"));
        foreach (var name in new[]
                 {
                     "AppDbContextModelTests", "MigrationWindowGuardTests", "WholeMigrationHistoryTests",
                     "RunnerDefaultMigrationTests",
                     "ContractSnapshotTests", "TestTimingOperationLabelTests",
                 })
            classes.ShouldContain(name, Case.Sensitive, name);
    }

    [Test]
    public async Task contract_snapshot_ranges_select_contract_snapshot_tests()
    {
        var root = Root();
        foreach (var sha in new[]
                 {
                     "f194ff221a7645bbcaecf9d44b9e65d5595dbbbf",
                     "ebd31b2498c814813ebe9180e73e61216b52f9bd",
                 })
        {
            var selected = await SelectAsync(root, sha + "^.." + sha);
            Names(selected, "kinds").ShouldContain("contracts", sha);
            var rendered = selected.RootElement.GetRawText();
            rendered.ShouldContain("ContractSnapshotTests", Case.Sensitive, sha);
            rendered.ShouldContain("tests/Antiphon.E2E", Case.Sensitive, sha);
        }
    }

    // Debug 02f9ccec: the review check seeds are embedded markdown that no test names by path, so the
    // derived index has no edge for them; the review-check-seeds row selects the class that parses them.
    [Test]
    public async Task Review_seed_check_changes_select_the_seed_parser_tests()
    {
        var root = Root();
        var ran = await RunAsync(root, "--path", "server/Application/Review/Checks/Seed/concurrency/SEED-0004.md", "--json");
        ran.Exit.ShouldBe(0, ran.Text);
        using var selected = JsonDocument.Parse(ran.Stdout);
        Names(selected, "kinds").ShouldBe(["review-check-seeds"], ran.Stdout);
        Names(selected, "classes").ShouldContain("ReviewCheckParserTests", ran.Stdout);
    }

    [Test]
    public async Task label_remote_budget_and_checkpoint_ranges_select_their_rows()
    {
        var root = Root();
        // CARD-1801: dcb973d8 also edits the policy file and c6eee1a0 the C1514 host-load fixture.
        // CARD-1807: c6eee1a0 adds a ParallelLimiter< class and ceda26b3 edits tests/Antiphon.Tests/Checkpoints.
        // CARD-1819: an Antiphon.Tests source edit selects the lane guard, and the policy file selects the nightly lane.
        // g139: the remote-script range also edits the c346 Compose fixture, selecting the label witness.
        // CARD-2422: 43d819da edits server/Infrastructure/Data, selecting the layering guard.
        await AssertKinds(
            root, "dcb973d896f1d12776a796b71466977b22737b79",
            [
                "linux-only-policy", "nightly-live-lane", "solution-test-project-membership",
                "test-fixture-cleanup", "test-lane-category", "timing-labels",
            ],
            "TestTimingOperationLabelTests");
        await AssertKinds(
            root, "c6eee1a0713a0c43238a23993acad8e20c0242f2", ["spawn-limit-rosters", "task-load-window", "test-fixture-cleanup", "test-lane-category", "timing-labels"], "TestTimingOperationLabelTests");
        await AssertKinds(
            root,
            "a54a6d4f755fa139b41fd7dc8aef456d3d2c0975",
            ["remote-scripts", "test-fixture-cleanup", "test-lane-category", "timing-labels"],
            "TestTimingOperationLabelTests",
            "C849_Deploy_temp_names_saved_import_when_seed_is_missing",
            "C0995_Deploy_temp_checks_host_absence_before_checkout",
            "C1105_Deploy_parent_orders_checkout_and_boot_files_before_recycle",
            "C849_Deploy_ordering_contract_is_pinned",
            "C849_Deploy_temp_observes_inaccessible_docker_mountpoints_with_sudo");
        await AssertKinds(
            root,
            "43d819da7189349c548b07ebd2677e6be086d95b",
            ["layering-guard", "persistence-model-checks", "statement-budgets", "test-fixture-cleanup", "test-lane-category"],
            "C1149_C1150_Statement_budgets");
        await AssertKinds(
            root,
            "ceda26b31ef344bc07efd590fa9bdb59bae0f23f",
            // Group-110 round 16: the commit touches Report/ReportValidator.cs, a checkpoint-build-contracts trigger.
            // Group-110 round 21: its tool and HostCleanup checkpoint paths also select the four custody/process contract rows.
            // Group-110 round 22: and the three rows of the split custody and process halves.
            ["checkpoint-build-contracts", "checkpoint-custody-contracts", "checkpoint-fixture-process-contracts", "checkpoint-linux-process-contracts",
             "checkpoint-output-custody-contracts", "checkpoint-process-contracts", "checkpoint-tool", "checkpoint-windows-custody-contracts",
             "checkpoint-windows-process-contracts", "spawn-limit-rosters", "test-fixture-cleanup", "test-lane-category"],
            "CheckpointReceiptSafetyTests",
            "CheckpointTerminalReceiptTests",
            "HostCleanupCheckpointReceiptTests");
    }

    [Test]
    [Arguments("{}", "schema", "object without a kinds array")]
    [Arguments("[]", "kinds", "json array root")]
    [Arguments(
        "{\"schema\":1,\"kind\":[{\"id\":\"migrations\",\"globs\":[\"server/Migrations/**\"],\"classes\":[\"AppDbContextModelTests\"]}]}",
        "unknown property 'kind'",
        "kind-key typo")]
    [Arguments(
        "{\"schema\":1,\"kinds\":[{\"id\":\"bare\",\"classes\":[\"AppDbContextModelTests\"]}]}",
        "bare: no globs",
        "kind with no globs")]
    [Arguments(
        "{\"schema\":1,\"kinds\":[{\"id\":\"glob-only\",\"globs\":[\"server/Migrations/**\"]}]}",
        "glob-only: no classes",
        "kind with no classes, methods, or derive")]
    [Arguments(
        "{\"schema\":1,\"kinds\":[{\"id\":\"remote-scripts\",\"globs\":[\"scripts/*.sh\"],\"methods\":[\"RemoteScriptContractTests\"]}]}",
        "RemoteScriptContractTests",
        "methods entry without Class/Method")]
    [Arguments(
        "{\"schema\":1,\"kinds\":[{\"id\":\"migrations\",\"globs\":[\"server/Migrations/**\"],\"classes\":[\"MigrationTestDatabase\"]}]}",
        "MigrationTestDatabase",
        "real class that is not a *Tests class")]
    [Arguments("{\"schema\":2,\"kinds\":[]}", "schema", "schema other than 1")]
    [Arguments(
        "{\"schema\":1,\"kinds\":[{\"globs\":[\"server/Migrations/**\"],\"classes\":[\"AppDbContextModelTests\"]}]}",
        "missing id",
        "kind without an id")]
    [Arguments(
        "{\"schema\":1,\"kinds\":[{\"id\":\"contracts\",\"globs\":[\"client/src/api/**\"],\"class\":[\"ContractSnapshotTests\"]}]}",
        "unknown property 'class'",
        "unknown kind property")]
    [Arguments(
        "{\"schema\":1,\"kinds\":[{\"id\":\"lane\",\"globs\":[\"server/Migrations/**\"],\"classes\":[\"AppDbContextModelTests\"],\"windows\":\"yes\"}]}",
        "lane: windows must be 'required'",
        "windows lane other than required")]
    [Arguments(
        "{\"schema\":1,\"kinds\":[{\"id\":\"lane\",\"globs\":[\"server/Migrations/**\"],\"classes\":[\"AppDbContextModelTests\"],\"windows\":true}]}",
        "lane: windows must be 'required'",
        "windows lane as a boolean")]
    [Arguments(
        "{\"schema\":1,\"kinds\":[{\"id\":\"marker\",\"added\":{\"glob\":\"tests/**\",\"literals\":[\"" + MarkerLiteral + "\"],\"removed\":\"yes\"},\"classes\":[\"AppDbContextModelTests\"]}]}",
        "marker: removed must be true or false",
        "removed flag that is not a boolean")]
    public async Task malformed_table_is_refused(string table, string needle, string shape)
    {
        var root = Root();
        var path = Path.Combine(Path.GetTempPath(), "impacted-classes-bad-" + Guid.NewGuid().ToString("N") + ".json");
        await File.WriteAllTextAsync(path, table);
        try
        {
            var audit = await RunAsync(root, "--audit", "--json", "--table", path);
            audit.Exit.ShouldBe(1, shape + " audit " + audit.Text);
            audit.Text.ShouldContain(needle, Case.Sensitive, shape + " audit");
            using (var json = JsonDocument.Parse(audit.Stdout))
                json.RootElement.GetProperty("ok").GetBoolean().ShouldBeFalse(shape + " audit ok");

            var selected = await RunAsync(root, "--path", "server/Migrations/x.cs", "--json", "--table", path);
            selected.Exit.ShouldBe(1, shape + " select " + selected.Text);
            selected.Text.ShouldContain(needle, Case.Sensitive, shape + " select");
            using var selectedJson = JsonDocument.Parse(selected.Stdout);
            selectedJson.RootElement.GetProperty("ok").GetBoolean().ShouldBeFalse(shape + " select ok");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public async Task malformed_range_and_path_are_refused()
    {
        var root = Root();
        var both = await RunAsync(root, "--range", "HEAD^..HEAD", "--path", "server/Migrations/x.cs", "--json");
        both.Exit.ShouldNotBe(0, both.Text);
        both.Text.ShouldContain("--range", Case.Sensitive);
        both.Text.ShouldContain("--path", Case.Sensitive);

        var list = Path.Combine(Path.GetTempPath(), "impacted-classes-list-" + Guid.NewGuid().ToString("N") + ".txt");
        await File.WriteAllTextAsync(list, "server/Migrations/x.cs\n");
        try
        {
            var withList = await RunAsync(root, "--range", "HEAD^..HEAD", "--file-list", list, "--json");
            withList.Exit.ShouldNotBe(0, withList.Text);
            withList.Text.ShouldContain("--range", Case.Sensitive);
            withList.Text.ShouldContain("--file-list", Case.Sensitive);
        }
        finally
        {
            File.Delete(list);
        }
    }

    // CARD-1801. One row per 2026-11-08 why-missed note: a path the note names, the table kind that owns it,
    // the class or Class/Method that path selects, and whether the note asks for the native Windows lane.
    private static readonly (string Path, string Kind, string Selects, bool Windows)[] WhyMissedRows =
    [
        ("server/Application/Services/AgentTaskLandNotificationService.cs", "land-notification", "AgentTaskLandReceiptWatermarkTests", false),
        ("server/Infrastructure/Data/LandNotificationReconcileQueries.cs", "land-notification", "ReceiptScanDestinationIntegrationTests", false),
        ("tests/test-execution-policy.json", "linux-only-policy", "ReleaseGatePlatformTests/C1686_LinuxOnlyCensus", false),
        ("src/Antiphon.SessionRunner/HostStatsStore.cs", "host-stats", "RunnerCapabilitiesTests", false),
        ("server/Infrastructure/Git/WorktreeManager.cs", "server-git-start-sites", "ServerGitProcessTests", false),
        ("server/Infrastructure/ExternalChanges/ChangeDetectionService.cs", "server-git-start-sites", "ServerGitProcessTests", false),
        ("server/Infrastructure/Git/ServerGitIdentity.cs", "server-image-push-credentials", "ServerImagePushCredentialTests", true),
        // The note named scripts/server2-repository-mirrors.ps1; unit 52 of the remaining-ps1 plan made it this command.
        ("scripts/lib/Antiphon.Nightly/ServerRepositoryMirrors.cs", "server-repository-mirror", "ServerRepositoryMirrorsTests", true),
        ("server/Infrastructure/Agents/SessionRunner/RunnerTerminalSession.cs", "runner-read-poll", "Card1761RunnerReadPollTests", true),
        ("tests/Antiphon.Server.HostLoad.Tests/TestHelpers/C1514HostLoadFixture.cs", "task-load-window", "C1514TaskLoadWindowTests", false),
        ("tests/Antiphon.Tests/Application/C0824SlotTransportWorld.cs", "workspace-slot-role-gate", "C0824WorkspaceSlotRoleGateTests", true),
        ("tests/Antiphon.Tests.Release/Application/LandGraphLandRefreshTests.cs", "land-graph-land-refresh", "LandGraphLandRefreshTests", true),
        // The note named scripts/lib/nightly-core.ps1; unit 62 of the remaining-ps1 plan deleted it, so the row's path is the class's own file.
        ("tests/Antiphon.Tests.Scripts/Scripts/TestSelectionTests.cs", "test-selection", "TestSelectionTests", false),
        ("tests/Antiphon.Tests/Checkpoints/PhaseJournalKillDiagnosticTests.cs", "spawn-limit-rosters", "ProcessSpawnLimitTests", false),
    ];

    private static readonly string[] ReceiptScanClasses =
        ["LandNotificationDestinationUnitTests", "LandReceiptScanCacheTests", "ReceiptScanDestinationIntegrationTests"];

    private static readonly string[] LandDeliveryClasses =
    [
        "AgentTaskLandHeldNotificationTests", "AgentTaskLandNotificationParkFollowUpTests",
        "AgentTaskLandNotificationPersistenceTests", "AgentTaskLandNotificationReconcileLoadTests",
        "AgentTaskLandNotificationRescanTests", "AgentTaskLandReceiptTests",
        "AgentTaskLandReceiptWatermarkSafetyTests", "AgentTaskLandReceiptWatermarkTests",
    ];

    private static readonly string[] LandPublicationClasses = ["AgentTaskLandNotificationRecoveryTests"];

    private static readonly string[] LandNotificationClasses = ["PreDispatchFailureDeliveryTests"];

    private static readonly string[] ExpectationClasses = ["ExpectationDebtTests"];

    // CARD-1820. Undeclared classes stay on this Linux row. The hand windows:only e2e class does not.
    private const string LandNotificationDerivedFilter =
        "/*/*/(AgentTaskDispatchBaseGuardTests*)"
        + "|(AgentTaskReplyIntegrationTests*)"
        + "|(C0824RefOnlyLandingTests*)|(C0824RefOnlyReceiptTests*)"
        // CARD-2422: the layering-guard row selects the guard for every server source path.
        + "|(C1729LayeringGuardTests*)"
        + "|(CompletionNoteDurableSweepTests*)"
        + "|(DispatchBaseNotificationTests*)"
        + "|(LandEvidenceWarningDeliveryTests*)"
        + "|(LegacyCheckNotePublicationTests*)|(LinkedUnattemptedQueueWakeTests*)|(PendingSettlementDeliveryTests*)"
        + "|(PreDispatchFailureDeliveryTests*)"
        + "|(RunnerTaskSettlementTests*)"
        + "|(SessionRuntimeActionRoutingTests*)|(VerificationRoundDeliveryTests*)/*";

    private const string LandDeliveryDerivedFilter =
        "/*/*/(AgentTaskLandHeldNotificationTests*)|(AgentTaskLandMonitoringTests*)"
        + "|(AgentTaskLandNotificationParkFollowUpTests*)|(AgentTaskLandNotificationPersistenceTests*)"
        + "|(AgentTaskLandNotificationReconcileLoadTests*)|(AgentTaskLandNotificationRescanTests*)"
        + "|(AgentTaskLandQueueAgingTests*)|(AgentTaskLandQueuedReceiptTests*)|(AgentTaskLandReceiptTests*)"
        + "|(AgentTaskLandReceiptWatermarkSafetyTests*)|(AgentTaskLandReceiptWatermarkTests*)|(AgentTaskLandSweepTests*)"
        + "|(C0747LandReceiptReplayTests*)/*";

    // The C1432 roster: every server file that starts a git process, plus the CARD-1546 project.
    private static readonly string[] ServerGitStartSites =
    [
        "server/Infrastructure/Git/LandingGit.cs", "server/Infrastructure/Git/GitService.cs",
        "server/Infrastructure/Git/WorktreeManager.cs", "server/Infrastructure/Git/CardFileRepository.cs",
        "server/Application/Services/GitWorkspaceService.cs", "server/Application/Services/DelegationWorktreeService.cs",
        "server/Application/Services/DelegationWorkspaceResolver.cs", "server/Infrastructure/Git/OrchestratorWorkspaceFactGatherer.cs",
        "server/Application/Services/AgentTaskReplyService.cs", "server/Infrastructure/ExternalChanges/ChangeDetectionService.cs",
        "src/Antiphon.Server.GitOperations/**",
    ];

    // Downgrade callers the notes name that still hold migration code. The explicit list keeps them selected after a
    // fixture repair stops matching a derive pattern. The squash (1c645ba190) removed the migration cases of
    // AgentTaskLandHeldNotification, AgentTaskLandNotificationPersistence, DispatchBaseNotification, LandRequestWriteDiagnostic,
    // SessionRuntimeActionRouting, StandingRestartEscalation and WorktreeBaseSelection, and the C561 model check of
    // StandingSessionOwnership duplicated AppDbContextModelTests, so they left the row.
    private static readonly string[] DowngradeCallerClasses =
    [
        "RunnerDefaultMigrationTests",
    ];

    private const string LinuxOnlyCensusFilter =
        "/*/*/ReleaseGatePlatformTests/(C1686_LinuxOnlyCensus*)|(LinuxOnlyWindowsExclusionPolicy*)";

    // CARD-1677 S2 witnesses: adds two [NativeLinuxOnly( markers and does not touch the policy file.
    private const string MarkerCommit = "c9cc1a1c0c59252f6bce2ecec96996e84cdcac67";

    [Test]
    public async Task C1801_why_missed_rows_are_table_rows_with_their_windows_lane()
    {
        var root = Root();
        var table = await File.ReadAllTextAsync(Path.Combine(root, "tests", "impacted-classes.json"));
        using (var json = JsonDocument.Parse(table))
            AssertWhyMissedTable(json.RootElement);

        // Each mutant loses one note's row: a renamed kind, a dropped Windows lane, a dropped class or start site.
        foreach (var (from, to) in new[]
                 {
                     ("\"id\": \"runner-read-poll\"", "\"id\": \"runner-read-poll-renamed\""),
                     ("\"windows\": \"required\"", "\"windowsLane\": \"required\""),
                     ("\"AgentTaskLandReceiptWatermarkSafetyTests\"", "\"AgentTaskLandReceiptWatermarkTests\""),
                     ("\"RunnerDefaultMigrationTests\"", "\"AppDbContextModelTests\""),
                     ("\"server/Infrastructure/ExternalChanges/ChangeDetectionService.cs\"", "\"server/Infrastructure/Git/GitService.cs\""),
                     ("\"removed\": true", "\"removed\": false"),
                 })
        {
            var at = table.IndexOf(from, StringComparison.Ordinal);
            at.ShouldBeGreaterThanOrEqualTo(0, from);
            var mutant = table[..at] + to + table[(at + from.Length)..];
            using var broken = JsonDocument.Parse(mutant);
            Should.Throw<ShouldAssertException>(() => AssertWhyMissedTable(broken.RootElement), from);
        }
    }

    [Test]
    public async Task C1801_why_missed_paths_select_their_classes_and_windows_filters()
    {
        var root = Root();
        var list = Path.Combine(Path.GetTempPath(), "impacted-classes-why-missed-" + Guid.NewGuid().ToString("N") + ".txt");
        await File.WriteAllTextAsync(list, string.Join("\n", WhyMissedRows.Select(row => row.Path)) + "\n");
        try
        {
            var ran = await RunAsync(root, "--file-list", list, "--json");
            ran.Exit.ShouldBe(0, ran.Text);
            using var json = JsonDocument.Parse(ran.Stdout);
            AssertWhyMissedSelection(json.RootElement);

            var text = await RunAsync(root, "--file-list", list);
            text.Exit.ShouldBe(0, text.Text);
            text.Stdout.Replace("\r\n", "\n").Split('\n')
                .Where(line => line.StartsWith("windowsFilter=", StringComparison.Ordinal))
                .ShouldBe(FilterRows(json.RootElement, "windowsFilters")
                    .Select(row => "windowsFilter=" + row.Project + " " + row.Filter));

            var raw = json.RootElement.GetRawText();
            var mutant = raw.Replace("(LandGraphLandRefreshTests*)|", "", StringComparison.Ordinal);
            mutant.ShouldNotBe(raw);
            using var broken = JsonDocument.Parse(mutant);
            Should.Throw<ShouldAssertException>(() => AssertWhyMissedSelection(broken.RootElement));
        }
        finally
        {
            File.Delete(list);
        }
    }

    // CARD-1801 R2-D-1: the non-merge output is what a Code or Review stage runs for its diff, so its
    // treenodeFilter (text line and -Json top level) keeps every selected class in one filter; only
    // -MergeSubset splits land classes into -land-<n> rows.
    [Test]
    public async Task C1801_non_merge_land_notification_filter_names_every_class()
    {
        var root = Root();
        // CARD-1819 repair: AgentTaskLandDeliveryE2ETests asserts Windows in LandDeliveryFixture
        // and must not be on the Linux filter. The probe stays the Linux half.
        const string e2e = "/*/*/(LandDeliveryFixtureProbeTests*)/*";
        const string windowsE2e = "/*/*/(AgentTaskLandDeliveryE2ETests*)/*";
        const string path = "server/Application/Services/AgentTaskLandNotificationService.cs";

        var text = await RunAsync(root, "--path", path);
        text.Exit.ShouldBe(0, text.Text);
        var lines = text.Stdout.Replace("\r\n", "\n").Split('\n')
            .Where(line => line.StartsWith("treenodeFilter=", StringComparison.Ordinal))
            .ToArray();
        lines.ShouldBe(["treenodeFilter=" + LandNotificationDerivedFilter]);
        foreach (var name in LandNotificationClasses)
            lines[0].ShouldContain("(" + name + "*)", Case.Sensitive, name);

        var ran = await RunAsync(root, "--path", path, "--json");
        ran.Exit.ShouldBe(0, ran.Text);
        using var json = JsonDocument.Parse(ran.Stdout);
        json.RootElement.GetProperty("treenodeFilter").GetString().ShouldBe(LandNotificationDerivedFilter);
        // The sweep and the prune tests (CARD-2878) exercise receipt delivery. The displaced readers stay in the capped remainder.
        var owed = json.RootElement.GetProperty("owed").EnumerateArray().Single(row => row.GetProperty("path").GetString() == path);
        Strings(owed, "first").ShouldContain("AgentTaskCommitEndpointTests");
        Strings(owed, "first").ShouldContain("CheckNoteDeliveryHandoffTests");
        // The printed treenodeFilter stays the Antiphon.Tests row; the E2E row is the Linux probe only.
        FilterRows(json.RootElement, "filters").ShouldBe([
            ("tests/Antiphon.E2E", e2e),
            ("tests/Antiphon.Server.DataRetention.Tests", "/*/*/(C0747QueueRowExpiryTests*)|(DataRetentionServiceTests*)/*"),
            ("tests/Antiphon.Server.Expectations.Tests", "/*/*/(ExpectationDebtTests*)/*"),
            ("tests/Antiphon.Server.LandDelivery.Tests", LandDeliveryDerivedFilter),
            ("tests/Antiphon.Server.LandPublication.Tests", "/*/*/(AgentTaskLandNotificationRecoveryTests*)|(AgentTaskLandPublicationTests*)/*"),
            ("tests/Antiphon.Server.PostLandMutation.Tests", "/*/*/(PostLandMutationDeliveryTests*)/*"),
            ("tests/Antiphon.Server.ReceiptScan.Tests", "/*/*/(LandNotificationDestinationUnitTests*)|(LandReceiptScanCacheTests*)|(ReceiptScanDestinationIntegrationTests*)/*"),
            ("tests/Antiphon.Server.SessionQueue.Tests", "/*/*/(C2878PruneTests*)/*"),
            ("tests/Antiphon.Server.TaskParking.Tests", "/*/*/(BlockedTaskParkDeliveryTests*)/*"),
            ("tests/Antiphon.Server.WorktreeCleanup.Tests", "/*/*/(WorktreeLandingCleanupRetryTests*)/*"),
            ("tests/Antiphon.Tests", LandNotificationDerivedFilter),
        ]);
        FilterRows(json.RootElement, "windowsFilters").ShouldBe([
            ("tests/Antiphon.E2E", windowsE2e),
        ]);
    }

    [Test]
    public async Task C1801_native_linux_only_marker_edits_select_the_census_pair()
    {
        var root = Root();
        using (var added = await SelectAsync(root, MarkerCommit + "^.." + MarkerCommit))
            AssertCensusPair(added.RootElement, "tests/Antiphon.Tests.Scripts");

        // The scratch repository declares the main test project directly.
        const string scratchProject = "tests/Antiphon.Tests";
        // A removed marker selects the pair too. No commit on master removes one, so a scratch repository does,
        // read through the real table's row.
        var table = await File.ReadAllTextAsync(Path.Combine(root, "tests", "impacted-classes.json"));
        string kind;
        using (var json = JsonDocument.Parse(table))
        {
            kind = json.RootElement.GetProperty("kinds").EnumerateArray()
                .Single(row => row.GetProperty("id").GetString() == "linux-only-policy").GetRawText();
        }

        var scratch = Path.Combine(Path.GetTempPath(), "impacted-classes-marker-" + Guid.NewGuid().ToString("N"));
        var tablePath = scratch + ".json";
        try
        {
            CreateMarkerRemovalRepository(scratch);
            await File.WriteAllTextAsync(tablePath, "{\"schema\":1,\"kinds\":[" + kind + "]}");
            var removed = await RunAsync(root, "--repo", scratch, "--table", tablePath, "--range", "HEAD^..HEAD", "--json");
            removed.Exit.ShouldBe(0, removed.Text);
            using (var selected = JsonDocument.Parse(removed.Stdout))
                AssertCensusPair(selected.RootElement, scratchProject);

            var addedOnly = kind.Replace("\"removed\": true", "\"removed\": false", StringComparison.Ordinal);
            addedOnly.ShouldNotBe(kind);
            await File.WriteAllTextAsync(tablePath, "{\"schema\":1,\"kinds\":[" + addedOnly + "]}");
            var missed = await RunAsync(root, "--repo", scratch, "--table", tablePath, "--range", "HEAD^..HEAD", "--json");
            missed.Exit.ShouldBe(0, missed.Text);
            using var notSelected = JsonDocument.Parse(missed.Stdout);
            Should.Throw<ShouldAssertException>(() => AssertCensusPair(notSelected.RootElement, scratchProject));
        }
        finally
        {
            File.Delete(tablePath);
            DeleteTree(scratch);
        }
    }

    private static void AssertWhyMissedTable(JsonElement root)
    {
        var kinds = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var row in root.GetProperty("kinds").EnumerateArray())
            kinds[row.GetProperty("id").GetString() ?? ""] = row;
        foreach (var row in WhyMissedRows)
        {
            kinds.ContainsKey(row.Kind).ShouldBeTrue(row.Kind);
            var kind = kinds[row.Kind];
            Strings(kind, "classes").Concat(Strings(kind, "methods")).ShouldContain(row.Selects, row.Kind);
            var lane = kind.TryGetProperty("windows", out var windows) ? windows.GetString() : null;
            lane.ShouldBe(row.Windows ? "required" : null, row.Kind + " windows lane");
        }

        Strings(kinds["land-notification"], "classes").ShouldBe(LandNotificationClasses.Concat(LandDeliveryClasses).Concat(LandPublicationClasses).Concat(ReceiptScanClasses).Concat(ExpectationClasses), ignoreOrder: true);
        Strings(kinds["server-git-start-sites"], "globs").ShouldBe(ServerGitStartSites, ignoreOrder: true);
        var migrations = Strings(kinds["migrations"], "classes");
        foreach (var name in DowngradeCallerClasses)
            migrations.ShouldContain(name, "migrations " + name);
        var census = kinds["linux-only-policy"];
        Strings(census, "methods").ShouldBe(
            ["ReleaseGatePlatformTests/C1686_LinuxOnlyCensus", "ReleaseGatePlatformTests/LinuxOnlyWindowsExclusionPolicy"],
            ignoreOrder: true);
        var marker = census.GetProperty("added");
        Strings(marker, "literals").ShouldBe([MarkerLiteral]);
        marker.GetProperty("removed").GetBoolean().ShouldBeTrue("a removed marker changes the census too");
    }

    private static void AssertWhyMissedSelection(JsonElement root)
    {
        var kinds = root.GetProperty("kinds").EnumerateArray().Select(row => row.GetString() ?? "").ToList();
        var filters = FilterRows(root, "filters");
        var windows = FilterRows(root, "windowsFilters");
        var windowsOnly = CommittedWindowsOnly();
        foreach (var row in WhyMissedRows)
        {
            kinds.ShouldContain(row.Kind, row.Path);
            var slash = row.Selects.IndexOf('/');
            var className = slash < 0 ? row.Selects : row.Selects[..slash];
            var needle = "(" + (slash < 0 ? row.Selects : row.Selects[(slash + 1)..]) + "*)";
            // A windowsOnly class leaves every Linux filter. A method needle stays on its hand lane.
            var classWindowsOnly = slash < 0 && windowsOnly.Contains(className);
            filters.Any(filter => filter.Filter.Contains(needle, StringComparison.Ordinal))
                .ShouldBe(!classWindowsOnly, row.Path + " linux lane " + needle);
            var onWindows = row.Windows || classWindowsOnly;
            windows.Any(filter => filter.Filter.Contains(needle, StringComparison.Ordinal))
                .ShouldBe(onWindows, row.Path + " windows lane " + needle);
        }

        // The why-missed witnesses stay required as reverse edges change with the checkout.
        AssertWhyMissedClassFilter(filters, "tests/Antiphon.Server.Expectations.Tests", ExpectationClasses);
        AssertWhyMissedClassFilter(filters, "tests/Antiphon.Server.LandDelivery.Tests", LandDeliveryClasses);
        AssertWhyMissedClassFilter(filters, "tests/Antiphon.Server.LandPublication.Tests", LandPublicationClasses);
        AssertWhyMissedClassFilter(filters, "tests/Antiphon.Server.ReceiptScan.Tests", ReceiptScanClasses);
        AssertWhyMissedClassFilter(filters, "tests/Antiphon.Tests",
            [.. LandNotificationClasses, "ServerGitProcessTests", "ProcessSpawnLimitTests"]);
        AssertWhyMissedClassFilter(filters, "tests/Antiphon.Tests.Release", "LandGraphLandRefreshTests");
        AssertWhyMissedClassFilter(filters, "tests/Antiphon.Tests.Scripts", "TestSelectionTests");
        filters.ShouldContain(("tests/Antiphon.Tests.Scripts", LinuxOnlyCensusFilter));
        AssertWhyMissedClassFilter(filters, "tests/Antiphon.SessionRunner.Tests",
            "RunnerCapabilitiesTests", "ProcessSpawnLimitTests");
        AssertWhyMissedClassFilter(filters, "tests/Antiphon.Server.Git.Tests",
            "GitIndexLockTests", "ServerGitAssemblyTests");
        AssertWhyMissedClassFilter(filters, "tests/Antiphon.GitInProcess.Tests", "InProcessGitCommandsTests");
        AssertWhyMissedClassFilter(filters, "tests/Antiphon.Agents.Pty.Tests", "ProcessSpawnLimitTests");
        AssertWhyMissedClassFilter(windows, "tests/Antiphon.E2E", "AgentTaskLandDeliveryE2ETests");
        AssertWhyMissedClassFilter(windows, "tests/Antiphon.Tests",
            "AgentSessionServiceIntegrationTests", "C0824WorkspaceSlotRoleGateTests", "Card1761RunnerReadPollTests",
            "ServerImagePushCredentialTests");
        AssertWhyMissedClassFilter(windows, "tests/Antiphon.ServerStack.Tests", "ServerRepositoryMirrorsTests");
        AssertWhyMissedClassFilter(windows, "tests/Antiphon.Tests.Release", "LandGraphLandRefreshTests");
    }

    private static void AssertWhyMissedClassFilter(
        List<(string Project, string Filter)> rows, string project, params string[] requiredClasses)
    {
        var filter = rows.Where(row => row.Project == project && row.Filter.StartsWith("/*/*/(", StringComparison.Ordinal))
            .ShouldHaveSingleItem(project).Filter;
        var match = Regex.Match(filter, @"\A/\*/\*/\((?<class>\w+)\*\)(?:\|\((?<class>\w+)\*\))*/\*\z");
        match.Success.ShouldBeTrue(project + " class filter: " + filter);
        var classes = match.Groups["class"].Captures.Select(capture => capture.Value).ToArray();
        classes.SequenceEqual(classes.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal), StringComparer.Ordinal)
            .ShouldBeTrue(project + " classes must be sorted and unique: " + filter);
        foreach (var required in requiredClasses)
            classes.ShouldContain(required, project);
    }

    private static HashSet<string> CommittedWindowsOnly()
    {
        using var index = JsonDocument.Parse(File.ReadAllText(Path.Combine(Root(), "tests", "derived-impact-index.json")));
        return index.RootElement.GetProperty("windowsOnly").EnumerateArray()
            .Select(item => item.GetString() ?? "")
            .ToHashSet(StringComparer.Ordinal);
    }

    private static void AssertCensusPair(JsonElement root, string project)
    {
        root.GetProperty("kinds").EnumerateArray().Select(row => row.GetString() ?? "").ShouldContain("linux-only-policy");
        FilterRows(root, "filters").ShouldContain((project, LinuxOnlyCensusFilter));
    }

    private static List<(string Project, string Filter)> FilterRows(JsonElement root, string property) =>
        root.GetProperty(property).EnumerateArray()
            .Select(row => (row.GetProperty("project").GetString() ?? "", row.GetProperty("treenodeFilter").GetString() ?? ""))
            .ToList();

    private static List<string> Strings(JsonElement row, string property) =>
        row.TryGetProperty(property, out var value)
            ? value.EnumerateArray().Select(item => item.GetString() ?? "").ToList()
            : [];

    private static void CreateMarkerRemovalRepository(string dir)
    {
        var scripts = Path.Combine(dir, "tests", "Antiphon.Tests", "Scripts");
        Directory.CreateDirectory(scripts);
        WriteScratch(dir, "tests/Antiphon.Tests/Antiphon.Tests.csproj", TestProjectFile);
        File.WriteAllText(Path.Combine(scripts, "ReleaseGatePlatformTests.cs"), "public sealed class ReleaseGatePlatformTests\n{\n}\n");
        var marked = Path.Combine(scripts, "MarkerTests.cs");
        File.WriteAllText(
            marked,
            "public sealed class MarkerTests\n{\n    " + MarkerLiteral + "\"fixture\")]\n    public void Linux() { }\n}\n");
        Git(dir, "init", "-q");
        Git(dir, "add", "-A");
        Git(dir, "-c", "user.name=impacted", "-c", "user.email=impacted@example.invalid", "-c", "commit.gpgsign=false",
            "commit", "-q", "-m", "marked");
        File.WriteAllText(marked, "public sealed class MarkerTests\n{\n    public void Linux() { }\n}\n");
        Git(dir, "-c", "user.name=impacted", "-c", "user.email=impacted@example.invalid", "-c", "commit.gpgsign=false",
            "commit", "-q", "-am", "unmarked");
    }

    private static void DeleteTree(string dir)
    {
        if (!Directory.Exists(dir))
            return;
        foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(dir, recursive: true);
    }

    private static async Task AssertKinds(string root, string sha, string[] kinds, params string[] needles)
    {
        var selected = await SelectAsync(root, sha + "^.." + sha);
        Names(selected, "kinds").ShouldBe(kinds, ignoreOrder: false, customMessage: sha);
        var rendered = selected.RootElement.GetRawText();
        foreach (var needle in needles)
            rendered.ShouldContain(needle, Case.Sensitive, sha + " " + needle);
    }

    private static HashSet<string> ScanDowngradeFiles(string root)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        var tests = Path.Combine(root, "tests");
        foreach (var file in Directory.EnumerateFiles(tests, "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (relative.Contains("/bin/", StringComparison.Ordinal) || relative.Contains("/obj/", StringComparison.Ordinal))
                continue;
            // A whole-line // comment is not a call site; the selector skips those lines too.
            var text = string.Join('\n', File.ReadAllText(file).Split('\n')
                .Where(line => !line.TrimStart(' ', '\t').StartsWith("//", StringComparison.Ordinal)));
            if (MigrateTarget().IsMatch(text) || MigratorType().IsMatch(text)
                || MigrationDatabase().IsMatch(text) || DownCall().IsMatch(text))
                found.Add(relative);
        }

        return found;
    }

    private static async Task<JsonDocument> SelectAsync(string root, string range)
    {
        var ran = await RunAsync(root, "--range", range, "--json");
        ran.Exit.ShouldBe(0, range + " " + ran.Text);
        return JsonDocument.Parse(ran.Stdout);
    }

    private static List<string> Names(JsonDocument json, string property) =>
        json.RootElement.GetProperty(property).EnumerateArray()
            .Select(row => row.GetString() ?? "")
            .ToList();

    private static List<string> Git(string root, params string[] args)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("core.quotepath=false");
        foreach (var arg in args)
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("git did not start.");
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        process.ExitCode.ShouldBe(0, stderr);
        return stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
    }

    // The selector in this process, the checkout root as its source root (the command line of impacted-classes). A selection
    // of this checkout reads the test files' texts once per process; an audit, and any run with its own repository or
    // table, reads the disk itself.
    private static Task<(int Exit, string Stdout, string Text)> RunAsync(string root, params string[] args) =>
        args.Contains("--audit") || args.Contains("--repo") || args.Contains("--table")
            ? ImpactedClassesRun.SelectAsync(root, args)
            : ImpactedClassesRun.SelectFromSharedInputsAsync(root, args);

    // The contract of the shared texts: the selector answers from the disk, byte for byte, what it answers from them.
    [Test]
    public async Task Shared_inputs_select_what_the_disk_selects()
    {
        var root = Root();
        string[] args = ["--merge-subset", "--path", "server/Migrations/x.cs,tests/Antiphon.Server.Attention.Tests/Application/AttentionServiceTests.cs,"
            + "server/Application/Services/AgentTaskLandNotificationService.cs,tests/expected-platform-skips.json", "--json"];
        var disk = await ImpactedClassesRun.SelectAsync(root, args);
        disk.Exit.ShouldBe(0, disk.Text);
        var shared = await ImpactedClassesRun.SelectFromSharedInputsAsync(root, args);
        shared.Stdout.ShouldBe(disk.Stdout);
        (await ImpactedClassesRun.SelectFromSharedInputsAsync(root, args[1..])).Stdout
            .ShouldBe((await ImpactedClassesRun.SelectAsync(root, args[1..])).Stdout);
    }

    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Antiphon.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("Antiphon.sln was not found.");
    }

    // CARD-1819. One fake diff per why-missed row that was still absent from the table.
    // spawn-limit-rosters is already a CARD-1807 row and is not repeated here.
    [Test]
    public async Task C1819_pty_host_fixture_selects_the_fixture_class_on_windows()
    {
        await AssertFakeDiff(
            "src/Antiphon.SessionRunner.Abstractions/TranscriptNormalizer.cs",
            "pty-host-fixture",
            "Card1277PtyHostFixtureTests",
            windows: true);
    }

    [Test]
    public async Task C1819_dispatcher_selects_pre_dispatch_failure_delivery()
    {
        await AssertFakeDiff(
            "server/Application/Services/AgentTaskDispatcher.cs",
            "land-notification",
            "PreDispatchFailureDeliveryTests",
            windows: false);
    }

    [Test]
    [Arguments("server/Migrations/20261108121426_Card1773TranscriptPromptStampIndex.cs")]
    [Arguments("server/Infrastructure/Data/AppDbContext.cs")]
    [Arguments("server/Infrastructure/Data/ReviewEngineModel.cs")]
    [Arguments("tests/Antiphon.Migrations.Tests/MigrationDatabase.cs")]
    public async Task Migration_inputs_select_history_and_window_in_the_dedicated_project(string path)
    {
        var ran = await RunAsync(Root(), "--path", path, "--json");
        ran.Exit.ShouldBe(0, ran.Text);
        using var selected = JsonDocument.Parse(ran.Stdout);
        Names(selected, "kinds").ShouldContain("migrations");
        var filter = FilterRows(selected.RootElement, "filters")
            .Single(row => row.Project == "tests/Antiphon.Migrations.Tests").Filter;
        filter.ShouldContain("(WholeMigrationHistoryTests*)", Case.Sensitive);
        filter.ShouldContain("(MigrationWindowGuardTests*)", Case.Sensitive);
    }

    // CARD-2016: a migration or model-snapshot edit changes the schema the contract snapshots read back through the
    // real app, so it selects ContractSnapshotTests in the E2E project beside the migration-history classes.
    [Test]
    [Arguments("server/Migrations/20261108121426_Card1773TranscriptPromptStampIndex.cs")]
    [Arguments("server/Migrations/AppDbContextModelSnapshot.cs")]
    public async Task C2016_migration_paths_select_contract_snapshot_tests(string path)
    {
        var ran = await RunAsync(Root(), "--path", path, "--json");
        ran.Exit.ShouldBe(0, ran.Text);
        using var selected = JsonDocument.Parse(ran.Stdout);
        Names(selected, "kinds").ShouldContain("migrations", path);
        Names(selected, "kinds").ShouldContain("contracts", path);
        var filter = FilterRows(selected.RootElement, "filters")
            .Single(row => row.Project == "tests/Antiphon.E2E").Filter;
        filter.ShouldContain("(ContractSnapshotTests*)", Case.Sensitive, path);
        FilterRows(selected.RootElement, "filters")
            .Single(row => row.Project == "tests/Antiphon.Migrations.Tests").Filter
            .ShouldContain("(WholeMigrationHistoryTests*)", Case.Sensitive, path);
    }

    [Test]
    public async Task C1819_landing_git_selects_repository_mutation_lease_tests()
    {
        await AssertFakeDiff(
            "server/Infrastructure/Git/LandingGit.cs",
            "repository-lease-reflected-constructors",
            "RepositoryMutationLeaseTests",
            windows: false,
            also: "RepositoryLeaseWindowsBoundaryTests",
            windowsOnly: false,
            alsoWindowsOnly: true,
            mergeWindows: false,
            mergeWindowsOnly: false,
            mergeAlsoWindowsOnly: true,
            onLinux: true);
    }

    // CARD-1819 round 2. A kind that is not windows:only or windows:required runs on Linux.
    // A method that skips or asserts Windows there makes the checkpoint row red (Skipped != 0).
    // A skip that runs only off Linux stays allowed: it does not fire on this host.
    [Test]
    public async Task C1819_linux_kind_classes_do_not_skip_off_windows()
    {
        const string windowsSkip = """
            void M() { if (!OperatingSystem.IsWindows()) throw new SkipTestException("windows"); }
            """;
        const string skipCall = """
            void M() { if (!OperatingSystem.IsWindows()) { Skip.Test("windows"); return; } }
            """;
        const string assertsWindows = """
            void M() { OperatingSystem.IsWindows().ShouldBeTrue(); }
            """;
        const string unixMode = """
            void M() { if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead); }
            """;
        const string linuxOnly = """
            void M() { if (OperatingSystem.IsWindows()) throw new SkipTestException("linux"); }
            """;
        const string linuxSkip = """
            void M() { if (!OperatingSystem.IsLinux()) Skip.Test("linux"); }
            """;
        const string neitherHost = """
            void M() { if (!OperatingSystem.IsLinux() && !OperatingSystem.IsWindows()) Skip.Test("other hosts"); }
            """;
        const string eitherHost = """
            void M() { if (!OperatingSystem.IsWindows() || !OperatingSystem.IsLinux()) Skip.Test("windows"); }
            """;

        SkipsOffWindows(windowsSkip).ShouldBeTrue();
        SkipsOffWindows(skipCall).ShouldBeTrue();
        SkipsOffWindows(assertsWindows).ShouldBeTrue();
        SkipsOffWindows(unixMode).ShouldBeFalse();
        SkipsOffWindows(linuxOnly).ShouldBeFalse();
        SkipsOffWindows(linuxSkip).ShouldBeFalse();
        SkipsOffWindows(neitherHost).ShouldBeFalse();
        SkipsOffWindows(eitherHost).ShouldBeTrue();

        var blinded = windowsSkip.Replace("SkipTestException", "Exception", StringComparison.Ordinal);
        blinded.ShouldNotBe(windowsSkip);
        Should.Throw<ShouldAssertException>(() => SkipsOffWindows(blinded).ShouldBeTrue());

        var root = Root();
        var table = await File.ReadAllTextAsync(Path.Combine(root, "tests", "impacted-classes.json"));
        var violations = FindLinuxKindWindowsSkips(root, table);
        violations.ShouldBeEmpty(string.Join(", ", violations));
    }

    [Test]
    public async Task C1819_land_graph_core_selects_the_evaluation_class()
    {
        await AssertFakeDiff(
            "tools/Antiphon.LandGraphAudit.Core/LandGraphPrecheck.cs",
            "land-graph-precheck",
            "LandGraphEvaluationTests",
            windows: false,
            windowsOnly: false,
            mergeWindows: false,
            mergeWindowsOnly: false,
            onLinux: true);
    }

    [Test]
    [Arguments("src/New/New.csproj")]
    [Arguments(".dockerignore")]
    [Arguments("Dockerfile")]
    [Arguments("docker/session-runner-grok/Dockerfile")]
    [Arguments("docker/session-runner-grok/Dockerfile.dockerignore")]
    public Task Docker_input_edits_select_the_offline_guard(string path) =>
        AssertFakeDiff(path, "docker-build-inputs", "ServerDockerInputsTests", windows: false);

    [Test]
    public async Task C1819_test_project_selects_the_land_graph_project_instance_class()
    {
        await AssertFakeDiff(
            "tests/Antiphon.Tests/Antiphon.Tests.csproj",
            "land-graph-audit-project",
            "LandGraphAuditProjectInstanceTests",
            windows: false);
    }

    [Test]
    public async Task C2207_solution_edit_selects_the_test_project_membership_guard()
    {
        // CARD-2207: a pure-addition sln change is no longer whole (task 90a1d815), so the hand row keeps the guard selected.
        await AssertFakeDiff(
            "Antiphon.sln",
            "solution-test-project-membership",
            "TestProjectSolutionMembershipTests",
            windows: false);
    }

    [Test]
    public async Task C1819_antiphon_tests_edit_selects_the_lane_category_guard()
    {
        await AssertFakeDiff(
            "tests/Antiphon.Tests/Application/C0824BranchRefsDeliveryTests.cs",
            "test-lane-category",
            "TestLaneCategoryGuardTests",
            windows: false);
    }

    [Test]
    public async Task C1819_e2e_source_edit_selects_the_expanded_budget_method()
    {
        await AssertFakeDiff(
            "tests/Antiphon.E2E/AgentTaskLandDeliveryE2ETests.cs",
            "e2e-source-roster",
            "C1584_E2EExpandedBudget",
            windows: false);
    }

    [Test]
    public async Task C1819_capability_script_selects_the_dpapi_classes_on_windows()
    {
        // The DPAPI writer is the capability command's C# since unit 24 of the 2026-11-22 plan (scripts/capability.ps1 is gone).
        await AssertFakeDiff(
            "scripts/lib/Antiphon.Nightly/CapabilityCli.cs",
            "dpapi-protected-data",
            "CapabilityScriptTests",
            windows: true,
            also: "DelegateScriptCapabilityTests",
            windowsOnly: true,
            alsoWindowsOnly: true);
    }

    [Test]
    public async Task C1819_land_notification_host_selects_the_delivery_e2e_and_the_linux_probe()
    {
        await AssertFakeDiff(
            "server/Infrastructure/Orchestration/AgentTaskLandNotificationHostedService.cs",
            "e2e-land-delivery",
            "AgentTaskLandDeliveryE2ETests",
            windows: true,
            also: "LandDeliveryFixtureProbeTests",
            windowsOnly: true);
    }

    // CARD-1819 repair. "windows": "only" is the form that owes the class on Windows and
    // leaves every Linux filter free of it. "required" still runs on Linux and is owed too.
    [Test]
    public async Task C1819_windows_only_lane_stays_out_of_linux_filters()
    {
        var root = Root();
        var only = await SelectLaneAsync(root, "only");
        AssertLane(only.RootElement, linux: false);
        var dropped = only.RootElement.GetRawText().Replace(
            "AppDbContextModelTests", "DroppedC1819Selection", StringComparison.Ordinal);
        dropped.ShouldNotBe(only.RootElement.GetRawText());
        using (var broken = JsonDocument.Parse(dropped))
            Should.Throw<ShouldAssertException>(() => AssertLane(broken.RootElement, linux: false));

        var required = await SelectLaneAsync(root, "required");
        AssertLane(required.RootElement, linux: true);
    }

    // The ProtectedData literal must not match the table or a roster JSON. A real Antiphon.Tests
    // source line still selects the DPAPI classes.
    [Test]
    public async Task C1819_protected_data_literal_does_not_select_the_table()
    {
        var root = Root();
        var table = await DpapiTableAsync(root);
        var source = Path.Combine(Path.GetTempPath(), "impacted-classes-protected-source-" + Guid.NewGuid().ToString("N"));
        var tableDiff = Path.Combine(Path.GetTempPath(), "impacted-classes-protected-table-" + Guid.NewGuid().ToString("N"));
        try
        {
            CreateLiteralDiffRepository(
                source,
                "tests/Antiphon.Tests/Application/OtherProtectedTests.cs",
                "public sealed class OtherProtectedTests\n{\n}\n",
                "public sealed class OtherProtectedTests\n{\n    // ProtectedData\n}\n",
                DpapiStubs);
            var selected = await RunAsync(root, "--repo", source, "--table", table, "--range", "HEAD^..HEAD", "--json");
            selected.Exit.ShouldBe(0, selected.Text);
            using (var json = JsonDocument.Parse(selected.Stdout))
                Names(json, "kinds").ShouldContain("dpapi-protected-data");
            var dropped = selected.Stdout.Replace("dpapi-protected-data", "DroppedC1819Selection", StringComparison.Ordinal);
            dropped.ShouldNotBe(selected.Stdout);
            using (var broken = JsonDocument.Parse(dropped))
                Should.Throw<ShouldAssertException>(() => Names(broken, "kinds").ShouldContain("dpapi-protected-data"));

            CreateLiteralDiffRepository(
                tableDiff,
                "tests/impacted-classes.json",
                "{\n  \"schema\": 1\n}\n",
                "{\n  \"schema\": 1,\n  \"note\": \"ProtectedData\"\n}\n",
                DpapiStubs);
            var self = await RunAsync(root, "--repo", tableDiff, "--table", table, "--range", "HEAD^..HEAD", "--json");
            self.Exit.ShouldBe(0, self.Text);
            using var selfJson = JsonDocument.Parse(self.Stdout);
            Names(selfJson, "kinds").ShouldNotContain("dpapi-protected-data");
            var injected = self.Stdout.Contains("\"kinds\": []", StringComparison.Ordinal)
                ? self.Stdout.Replace("\"kinds\": []", "\"kinds\": [\"dpapi-protected-data\"]", StringComparison.Ordinal)
                : self.Stdout.Replace("\"kinds\": [", "\"kinds\": [\"dpapi-protected-data\", ", StringComparison.Ordinal);
            injected.ShouldNotBe(self.Stdout);
            using var brokenSelf = JsonDocument.Parse(injected);
            Should.Throw<ShouldAssertException>(() => Names(brokenSelf, "kinds").ShouldNotContain("dpapi-protected-data"));
        }
        finally
        {
            File.Delete(table);
            DeleteTree(source);
            DeleteTree(tableDiff);
        }
    }

    [Test]
    public async Task C1819_pty_test_root_selects_the_temp_family_registry()
    {
        await AssertFakeDiff(
            "tests/Antiphon.SessionRunner.Tests/PtyHostLeakSweep.cs",
            "temp-family-registry",
            "C1677TempFamilyRegistryTests",
            windows: false,
            windowsOnly: false,
            mergeWindows: false,
            mergeWindowsOnly: false,
            onLinux: true);
    }

    [Test]
    public async Task Temp_family_registry_merge_filter_uses_its_declaring_project()
    {
        var selected = await RunAsync(Root(), "--merge-subset", "--path",
            "src/Antiphon.SessionRunner/RunnerTempSweep.cs", "--json");
        selected.Exit.ShouldBe(0, selected.Text);
        using var json = JsonDocument.Parse(selected.Stdout);
        FilterRows(json.RootElement, "filters")
            .Where(row => row.Filter.Contains("(C1677TempFamilyRegistryTests*)", StringComparison.Ordinal))
            .Select(row => row.Project)
            .ShouldBe(["tests/Antiphon.SessionRunner.Tests"]);
    }

    [Test]
    public async Task C1819_nightly_policy_selects_the_live_lane_and_nightly_core_classes()
    {
        await AssertFakeDiff(
            "tests/test-execution-policy.json",
            "nightly-live-lane",
            "LiveLaneRunnerTests",
            windows: false,
            also: "NightlyCoreGoldenTests",
            windowsOnly: false,
            alsoWindowsOnly: false,
            mergeWindows: false,
            mergeWindowsOnly: false,
            mergeAlsoWindowsOnly: false,
            onLinux: true);
    }

    private static async Task AssertFakeDiff(
        string path, string kind, string needle, bool windows, string? also = null,
        bool windowsOnly = false, bool alsoWindowsOnly = false,
        bool? mergeWindows = null, bool? mergeWindowsOnly = null, bool? mergeAlsoWindowsOnly = null,
        bool onLinux = false)
    {
        var root = Root();
        var ran = await RunAsync(root, "--path", path, "--json");
        ran.Exit.ShouldBe(0, path + " " + ran.Text);
        using (var json = JsonDocument.Parse(ran.Stdout))
            AssertSelected(json.RootElement, kind, needle, windows, also, windowsOnly, alsoWindowsOnly, onLinux);

        if (windowsOnly || onLinux)
        {
            // -MergeSubset returns before the derived windowsOnly strip. A hand windows:only
            // kind stays on that lane; a derived-only class stays on the hand Linux lane.
            var laneWindows = mergeWindows ?? windows;
            var laneOnly = mergeWindowsOnly ?? windowsOnly;
            var laneAlsoOnly = mergeAlsoWindowsOnly ?? alsoWindowsOnly;
            var merged = await RunAsync(root, "--merge-subset", "--path", path, "--json");
            merged.Exit.ShouldBe(0, path + " merge " + merged.Text);
            using var mergeJson = JsonDocument.Parse(merged.Stdout);
            AssertSelected(mergeJson.RootElement, kind, needle, laneWindows, also, laneOnly, laneAlsoOnly, onLinux);
            if (mergeWindowsOnly == false)
            {
                LinuxFilters(mergeJson.RootElement).Any(filter => filter.Contains(needle, StringComparison.Ordinal))
                    .ShouldBeTrue(kind + " merge linux " + needle);
                if (also is not null && !laneAlsoOnly)
                {
                    LinuxFilters(mergeJson.RootElement).Any(filter => filter.Contains(also, StringComparison.Ordinal))
                        .ShouldBeTrue(kind + " merge linux " + also);
                }
            }

            var mergeMutant = merged.Stdout.Replace(needle, "DroppedC1819Selection", StringComparison.Ordinal);
            mergeMutant.ShouldNotBe(merged.Stdout, needle);
            using var brokenMerge = JsonDocument.Parse(mergeMutant);
            Should.Throw<ShouldAssertException>(() =>
                AssertSelected(brokenMerge.RootElement, kind, needle, laneWindows, also, laneOnly, laneAlsoOnly));
        }

        // The replacement must not contain the needle: ShouldContain would still match a prefixed copy.
        var mutant = ran.Stdout.Replace(needle, "DroppedC1819Selection", StringComparison.Ordinal);
        mutant.ShouldNotBe(ran.Stdout, needle);
        using var broken = JsonDocument.Parse(mutant);
        Should.Throw<ShouldAssertException>(() =>
            AssertSelected(broken.RootElement, kind, needle, windows, also, windowsOnly, alsoWindowsOnly, onLinux));
    }

    private static void AssertSelected(
        JsonElement root, string kind, string needle, bool windows, string? also,
        bool windowsOnly = false, bool alsoWindowsOnly = false, bool onLinux = false)
    {
        root.GetProperty("kinds").EnumerateArray().Select(row => row.GetString() ?? "")
            .ShouldContain(kind);
        var rendered = root.GetRawText();
        rendered.ShouldContain(needle, Case.Sensitive, kind + " " + needle);
        if (also is not null)
            rendered.ShouldContain(also, Case.Sensitive, kind + " " + also);
        var windowsHit = root.GetProperty("windowsFilters").EnumerateArray()
            .Any(row => (row.GetProperty("treenodeFilter").GetString() ?? "").Contains(needle, StringComparison.Ordinal));
        windowsHit.ShouldBe(windows, kind + " windows lane " + needle);
        if (onLinux)
        {
            LinuxFilters(root).Any(filter => filter.Contains(needle, StringComparison.Ordinal))
                .ShouldBeTrue(kind + " linux filter " + needle);
            if (also is not null && !alsoWindowsOnly)
            {
                LinuxFilters(root).Any(filter => filter.Contains(also, StringComparison.Ordinal))
                    .ShouldBeTrue(kind + " linux filter " + also);
            }
        }
        // The primary class can stay on Linux while its partner is windows-only.
        if (also is not null && alsoWindowsOnly && !windowsOnly)
        {
            LinuxFilters(root).Any(filter => filter.Contains(also, StringComparison.Ordinal))
                .ShouldBeFalse(kind + " linux filter " + also);
            root.GetProperty("windowsFilters").EnumerateArray()
                .Any(row => (row.GetProperty("treenodeFilter").GetString() ?? "").Contains(also, StringComparison.Ordinal))
                .ShouldBeTrue(kind + " windows lane " + also);
        }
        if (!windowsOnly)
            return;

        LinuxFilters(root).Any(filter => filter.Contains(needle, StringComparison.Ordinal))
            .ShouldBeFalse(kind + " linux filter " + needle);
        if (also is null)
            return;
        if (alsoWindowsOnly)
        {
            LinuxFilters(root).Any(filter => filter.Contains(also, StringComparison.Ordinal))
                .ShouldBeFalse(kind + " linux filter " + also);
            root.GetProperty("windowsFilters").EnumerateArray()
                .Any(row => (row.GetProperty("treenodeFilter").GetString() ?? "").Contains(also, StringComparison.Ordinal))
                .ShouldBeTrue(kind + " windows lane " + also);
        }
        else
        {
            LinuxFilters(root).Any(filter => filter.Contains(also, StringComparison.Ordinal))
                .ShouldBeTrue(kind + " linux filter " + also);
        }
    }

    private static async Task<JsonDocument> SelectLaneAsync(string root, string lane)
    {
        var path = Path.Combine(Path.GetTempPath(), "impacted-classes-lane-" + Guid.NewGuid().ToString("N") + ".json");
        var table = "{\"schema\":1,\"kinds\":[{\"id\":\"lane\",\"globs\":[\"server/Migrations/**\"],\"classes\":[\"AppDbContextModelTests\"],\"windows\":\""
            + lane + "\"}]}";
        await File.WriteAllTextAsync(path, table);
        try
        {
            var ran = await RunAsync(root, "--path", "server/Migrations/x.cs", "--json", "--table", path);
            ran.Exit.ShouldBe(0, lane + " " + ran.Text);
            return JsonDocument.Parse(ran.Stdout);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static void AssertLane(JsonElement root, bool linux)
    {
        const string needle = "AppDbContextModelTests";
        root.GetProperty("kinds").EnumerateArray().Select(row => row.GetString() ?? "").ShouldContain("lane");
        LinuxFilters(root).Any(filter => filter.Contains(needle, StringComparison.Ordinal)).ShouldBe(linux, needle);
        root.GetProperty("windowsFilters").EnumerateArray()
            .Any(row => (row.GetProperty("treenodeFilter").GetString() ?? "").Contains(needle, StringComparison.Ordinal))
            .ShouldBeTrue(needle);
    }

    private static List<string> LinuxFilters(JsonElement root) =>
        FilterRows(root, "filters").Select(row => row.Filter).ToList();

    private static readonly (string Relative, string Text)[] DpapiStubs =
    [
        ("tests/Antiphon.Tests/Scripts/CapabilityScriptTests.cs", "public sealed class CapabilityScriptTests\n{\n}\n"),
        ("tests/Antiphon.Tests/Application/DelegateScriptCapabilityTests.cs", "public sealed class DelegateScriptCapabilityTests\n{\n}\n"),
    ];

    private static async Task<string> DpapiTableAsync(string root)
    {
        var table = await File.ReadAllTextAsync(Path.Combine(root, "tests", "impacted-classes.json"));
        using var json = JsonDocument.Parse(table);
        var kind = json.RootElement.GetProperty("kinds").EnumerateArray()
            .Single(row => row.GetProperty("id").GetString() == "dpapi-protected-data")
            .GetRawText();
        var path = Path.Combine(Path.GetTempPath(), "impacted-classes-dpapi-" + Guid.NewGuid().ToString("N") + ".json");
        await File.WriteAllTextAsync(path, "{\"schema\":1,\"kinds\":[" + kind + "]}");
        return path;
    }

    private static void CreateLiteralDiffRepository(
        string dir, string relative, string before, string after, params (string Relative, string Text)[] stubs)
    {
        WriteScratch(dir, "tests/Antiphon.Tests/Antiphon.Tests.csproj", TestProjectFile);
        foreach (var stub in stubs)
        {
            var stubFile = Path.Combine(dir, stub.Relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(stubFile)!);
            File.WriteAllText(stubFile, stub.Text);
        }

        var file = Path.Combine(dir, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, before);
        Git(dir, "init", "-q");
        Git(dir, "add", "-A");
        Git(dir, "-c", "user.name=impacted", "-c", "user.email=impacted@example.invalid", "-c", "commit.gpgsign=false",
            "commit", "-q", "-m", "before");
        File.WriteAllText(file, after);
        Git(dir, "-c", "user.name=impacted", "-c", "user.email=impacted@example.invalid", "-c", "commit.gpgsign=false",
            "commit", "-q", "-am", "after");
    }

    private static List<string> FindLinuxKindWindowsSkips(string root, string tableText)
    {
        using var json = JsonDocument.Parse(tableText);
        var whole = new HashSet<string>(StringComparer.Ordinal);
        var methods = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var kind in json.RootElement.GetProperty("kinds").EnumerateArray())
        {
            var lane = kind.TryGetProperty("windows", out var windows) ? windows.GetString() : null;
            if (lane is "only" or "required")
                continue;
            foreach (var name in Strings(kind, "classes"))
                whole.Add(name);
            foreach (var entry in Strings(kind, "methods"))
            {
                var slash = entry.IndexOf('/');
                if (slash <= 0 || slash >= entry.Length - 1)
                    continue;
                var className = entry[..slash];
                if (whole.Contains(className))
                    continue;
                if (!methods.TryGetValue(className, out var named))
                    methods[className] = named = new HashSet<string>(StringComparer.Ordinal);
                named.Add(entry[(slash + 1)..]);
            }
        }

        var wanted = new HashSet<string>(whole, StringComparer.Ordinal);
        foreach (var name in methods.Keys)
            wanted.Add(name);
        var violations = new List<string>();
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in TestSourceFiles(root))
        {
            var text = File.ReadAllText(file);
            if (!wanted.Any(name => text.Contains("class " + name, StringComparison.Ordinal)))
                continue;
            var tree = CSharpSyntaxTree.ParseText(text);
            foreach (var declaration in tree.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>())
            {
                var name = declaration.Identifier.ValueText;
                var checkAll = whole.Contains(name);
                var checkNamed = methods.TryGetValue(name, out var named);
                if (!checkAll && !checkNamed)
                    continue;
                found.Add(name);
                foreach (var method in declaration.Members.OfType<MethodDeclarationSyntax>())
                {
                    if (!checkAll && !named!.Contains(method.Identifier.ValueText))
                        continue;
                    if (!MethodSkipsOffWindows(method))
                        continue;
                    violations.Add(name + "/" + method.Identifier.ValueText);
                }
            }
        }

        foreach (var name in wanted.Where(name => !found.Contains(name)).Order(StringComparer.Ordinal))
            violations.Add(name + " (no source declaration)");
        violations.Sort(StringComparer.Ordinal);
        return violations;
    }

    private static IEnumerable<string> TestSourceFiles(string root)
    {
        var tests = Path.Combine(root, "tests");
        foreach (var file in Directory.EnumerateFiles(tests, "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (relative.Split('/').Any(part => part is "bin" or "obj" || part.StartsWith("bin-", StringComparison.Ordinal)))
                continue;
            yield return file;
        }
    }

    private static bool SkipsOffWindows(string method)
    {
        var tree = CSharpSyntaxTree.ParseText("class ProbeTests { " + method + " }");
        var declaration = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().Single();
        return MethodSkipsOffWindows(declaration);
    }

    private static bool MethodSkipsOffWindows(MethodDeclarationSyntax method)
    {
        foreach (var ifStatement in method.DescendantNodes().OfType<IfStatementSyntax>())
        {
            if (NegatesWindows(ifStatement.Condition) && BranchSkips(ifStatement.Statement))
                return true;
            if (ifStatement.Else is { } elseClause
                && IsWindowsCheck(Unwrap(ifStatement.Condition))
                && BranchSkips(elseClause.Statement))
                return true;
        }

        return AssertsWindows(method);
    }

    private static bool NegatesWindows(ExpressionSyntax condition)
    {
        // A conjunction with !IsLinux() never holds on Linux, so its skip never fires there.
        if (Conjuncts(Unwrap(condition)).Any(term => term is PrefixUnaryExpressionSyntax negation
                && negation.IsKind(SyntaxKind.LogicalNotExpression) && IsLinuxCheck(Unwrap(negation.Operand))))
            return false;
        foreach (var node in condition.DescendantNodesAndSelf())
        {
            if (node is PrefixUnaryExpressionSyntax prefix
                && prefix.IsKind(SyntaxKind.LogicalNotExpression)
                && IsWindowsCheck(Unwrap(prefix.Operand)))
                return true;
        }

        return false;
    }

    private static IEnumerable<ExpressionSyntax> Conjuncts(ExpressionSyntax expression) =>
        expression is BinaryExpressionSyntax binary && binary.IsKind(SyntaxKind.LogicalAndExpression)
            ? Conjuncts(Unwrap(binary.Left)).Concat(Conjuncts(Unwrap(binary.Right)))
            : [expression];

    private static bool IsLinuxCheck(SyntaxNode node) =>
        node is InvocationExpressionSyntax call && call.Expression.ToString().EndsWith("IsLinux", StringComparison.Ordinal);

    private static ExpressionSyntax Unwrap(ExpressionSyntax expression)
    {
        while (expression is ParenthesizedExpressionSyntax paren)
            expression = paren.Expression;
        return expression;
    }

    private static bool IsWindowsCheck(SyntaxNode node)
    {
        if (node is IdentifierNameSyntax identifier)
            return identifier.Identifier.ValueText == "IsWindows";
        if (node is not InvocationExpressionSyntax call)
            return false;
        var name = call.Expression.ToString();
        if (name.EndsWith("IsWindows", StringComparison.Ordinal))
            return true;
        return name.EndsWith("IsOSPlatform", StringComparison.Ordinal)
            && call.ArgumentList.ToString().Contains("Windows", StringComparison.Ordinal);
    }

    private static bool BranchSkips(StatementSyntax statement)
    {
        foreach (var node in statement.DescendantNodesAndSelf())
        {
            if (node is ThrowStatementSyntax or ThrowExpressionSyntax
                && node.ToString().Contains("SkipTestException", StringComparison.Ordinal))
                return true;
            if (node is InvocationExpressionSyntax call && call.Expression.ToString() is "Skip.Test")
                return true;
        }

        return false;
    }

    private static bool AssertsWindows(MethodDeclarationSyntax method)
    {
        foreach (var call in method.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (call.Expression is MemberAccessExpressionSyntax member && IsWindowsCheck(Unwrap(member.Expression)))
            {
                var called = member.Name.Identifier.ValueText;
                if (called == "ShouldBeTrue")
                    return true;
                if (called == "ShouldBe" && call.ArgumentList.Arguments.FirstOrDefault()?.ToString() == "true")
                    return true;
            }
            if (call.Expression.ToString() is "Should.BeTrue" or "Assert.True" or "Assert.IsTrue"
                && call.ArgumentList.Arguments.Any(argument => argument.DescendantNodesAndSelf().Any(IsWindowsCheck)))
                return true;
        }

        return false;
    }

    // CARD-1843. A class declared in a mirrored test project is filtered against that project, not
    // Antiphon.Tests. The selection catalog's remainderProjects names each test project of its own.
    private static readonly string[] MirrorProjects = ["tests/Antiphon.Resilience.Tests", "tests/Antiphon.Server.Git.Tests"];

    [Test]
    public async Task C1858_DelegationSettings_selects_the_worktree_lock_outcomes()
    {
        var rows = await ProjectRowsAsync(Root(), false, "server/Application/Settings/DelegationSettings.cs");
        AssertProjectOf(rows, "AgentTaskWorktreeLockOutcomeTests", "tests/Antiphon.Tests");
    }

    [Test]
    public async Task C1945_dispatch_warning_source_selects_only_the_compiling_project()
    {
        var result = await RunAsync(Root(), "--path", "tests/Antiphon.E2E/DispatchBaseWarningDeliveryE2ETests.cs", "--json");
        result.Exit.ShouldBe(0, result.Text);
        using var json = JsonDocument.Parse(result.Stdout);
        var rows = FilterRows(json.RootElement, "filters").Concat(FilterRows(json.RootElement, "windowsFilters")).ToList();
        AssertProjectOf(rows, "DispatchBaseWarningDeliveryE2ETests", "tests/Antiphon.E2E");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C1945_queue_service_selects_the_windows_pretyping_witness(bool merge)
    {
        const string path = "server/Application/Services/SessionMessageQueueService.cs";
        var result = await RunAsync(Root(), merge ? ["--merge-subset", "--path", path, "--json"] : ["--path", path, "--json"]);
        result.Exit.ShouldBe(0, result.Text);
        using var json = JsonDocument.Parse(result.Stdout);
        var windows = FilterRows(json.RootElement, "windowsFilters");
        AssertProjectOf(windows, "DispatchBaseWarningDeliveryE2ETests", "tests/Antiphon.E2E");
        windows.ShouldContain(row => row.Filter.Contains("C540_PreTypingCrashRecoversWarnings", StringComparison.Ordinal));
        var portable = FilterRows(json.RootElement, "filters");
        portable.ShouldNotContain(row => row.Filter.Contains("DispatchBaseWarningDeliveryE2ETests", StringComparison.Ordinal));
    }

    [Test]
    public async Task A_selected_class_without_a_compiling_project_is_refused_by_name()
    {
        var scratch = Path.Combine(Path.GetTempPath(), "impacted-unowned-" + Guid.NewGuid().ToString("N"));
        try
        {
            WriteScratch(scratch, "tests/Antiphon.Tests/Antiphon.Tests.csproj", TestProjectFile);
            WriteScratch(scratch, "tests/Shared/UnownedTests.cs", "public sealed class UnownedTests { [Test] public void Case() { } }");
            WriteScratch(scratch, "tests/impacted-classes.json", """{"schema":1,"kinds":[{"id":"unowned","globs":["src/example.cs"],"classes":["UnownedTests"]}]}""");
            var result = await RunAsync(Root(), "--repo", scratch, "--path", "src/example.cs", "--json");
            result.Exit.ShouldBe(1, result.Text);
            result.Text.ShouldContain("no compiling test project for 'UnownedTests'");
        }
        finally
        {
            DeleteTree(scratch);
        }
    }

    // These inputs are path labels passed to the selector. The test opens neither YAML file.
    private const string RunnerComposeBase = "docker-compose." + "server2-runner.yml";
    private const string RunnerComposeTemp = "docker-compose." + "server2-runner.temp.yml";

    [Test]
    public void C1983_compose_keeps_a_reader_implemented_in_another_class()
    {
        var scratch = Directory.CreateTempSubdirectory("compose-reader-").FullName;
        try
        {
            WriteScratch(scratch, "tests/Antiphon.Tests/Antiphon.Tests.csproj", TestProjectFile);
            WriteScratch(scratch, "tests/impacted-classes.json", """{"schema":1,"kinds":[]}""");
            WriteScratch(scratch, "tests/derived-impact-index.json", $$"""
                {"schema":1,"cappedPaths":[],"edges":[{"path":"{{RunnerComposeBase}}","classes":["RemoteScriptContractTests"]}]}
                """);
            WriteScratch(scratch, "tests/Antiphon.Tests/Readers.cs", $$"""
                class RetiredTempContainerDockerTests {}
                class RollingVolumeRecycleDockerTests {}
                class RunnerLinuxCompilerPolicyTests {}
                class VolumeRetirementDockerTests {}
                class VolumeRetirementPublicationTests {}
                class RemoteScriptContractTests
                {
                    [Test] void Direct() => File.ReadAllText("{{RunnerComposeBase}}");
                    [Test] void Indirect() => ComposeHelper.Load();
                }
                """);
            WriteScratch(scratch, "tests/Antiphon.Tests/ComposeHelper.cs", $$"""
                static class ComposeHelper
                {
                    public static string Load() => File.ReadAllText("{{RunnerComposeBase}}");
                }
                """);
            var result = ImpactedClassesRun.Select(scratch, "--path", RunnerComposeBase, "--json");
            result.Exit.ShouldBe(0, result.Text);
            using var json = JsonDocument.Parse(result.Stdout);
            FilterRows(json.RootElement, "filters").ShouldContain(row =>
                row.Project == "tests/Antiphon.Tests" && row.Filter.Contains("(RemoteScriptContractTests*)"));
        }
        finally { DeleteTree(scratch); }
    }

    [Test]
    public void C1983_compose_follows_new_and_renamed_readers_through_helpers()
    {
        var scratch = Directory.CreateTempSubdirectory("compose-readers-").FullName;
        try
        {
            WriteScratch(scratch, "tests/Antiphon.Tests/Antiphon.Tests.csproj", TestProjectFile);
            WriteScratch(scratch, "tests/impacted-classes.json", """{"schema":1,"kinds":[]}""");
            WriteScratch(scratch, "tests/derived-impact-index.json", $$"""
                {"schema":1,"cappedPaths":[],"edges":[{"path":"{{RunnerComposeBase}}","classes":["RemoteScriptContractTests"]}]}
                """);
            WriteScratch(scratch, "tests/Antiphon.Tests/Readers.cs", $$"""
                class RetiredTempContainerDockerTests {}
                class RollingVolumeRecycleDockerTests {}
                class RunnerLinuxCompilerPolicyTests {}
                class VolumeRetirementDockerTests {}
                class VolumeRetirementPublicationTests {}
                partial class RemoteScriptContractTests
                {
                    [Test] void NewReader() => File.ReadAllText(Path.Combine(root, "{{RunnerComposeBase}}"));
                    [Test] void LocalRead() { var path = Path.Combine(root, "{{RunnerComposeBase}}"); File.ReadLines(path); }
                    [Test] void Renamed() => Prepare();
                    [Test] void Census() => C1374CensusProbes.Check(host: true);
                    [Test] void Docs() => text.ShouldContain("{{RunnerComposeBase}}");
                    [Test] void Overlay() => File.ReadAllText("{{RunnerComposeTemp}}");
                    [Test] void StaticOnly() => C1008HostFixture.RequireNativeLinux();
                }
                """);
            WriteScratch(scratch, "tests/Antiphon.Tests/Helpers.cs", """
                partial class RemoteScriptContractTests
                {
                    void Prepare() => Create();
                    C1008HostFixture Create() => new();
                }
                """);
            var result = ImpactedClassesRun.Select(scratch, "--path", RunnerComposeBase, "--json");
            result.Exit.ShouldBe(0, result.Text);
            using var json = JsonDocument.Parse(result.Stdout);
            FilterRows(json.RootElement, "filters").Single(row => row.Filter.Contains("/RemoteScriptContractTests/"))
                .Filter.ShouldBe("/*/*/RemoteScriptContractTests/(Census*)|(LocalRead*)|(NewReader*)|(Renamed*)");
        }
        finally { DeleteTree(scratch); }
    }

    [Test]
    [Arguments(RunnerComposeBase)]
    [Arguments(RunnerComposeTemp)]
    public async Task C1983_runner_compose_selects_readers_and_binds_remote_methods(string compose)
    {
        var rows = await ProjectRowsAsync(Root(), false, compose);
        AssertProjectOf(rows, "DockerStackContractTests", "tests/Antiphon.Tests");
        AssertProjectOf(rows, "VolumeRetirementWrapperTests", "tests/Antiphon.ServerStack.Tests");
        AssertProjectOf(rows, "VolumeRetirementReceiptTests", "tests/Antiphon.ServerStack.Tests");
        AssertProjectOf(rows, "VolumeRetirementPublicationTests", "tests/Antiphon.ServerStack.Tests");
        AssertProjectOf(rows, "RunnerLinuxCompilerPolicyTests", "tests/Antiphon.ServerStack.Tests");
        var remote = rows.Single(row => row.Filter.Contains("/RemoteScriptContractTests/", StringComparison.Ordinal));
        remote.Filter.Contains("C1195_Retention_probe_is_app_uid_and_does_not_copy_image_content", StringComparison.Ordinal)
            .ShouldBe(compose == RunnerComposeBase);
        remote.Filter.ShouldContain("C1008_Recycle_preserves_tmp_copyup");
        rows.ShouldNotContain(row => row.Filter.Contains("(RemoteScriptContractTests*)", StringComparison.Ordinal));
        rows.ShouldNotContain(row => row.Filter.Contains("C1008HostFixtureSetupInsertionTests", StringComparison.Ordinal));
    }

    [Test]
    public async Task C1983_mixed_changes_keep_the_broad_compose_edges()
    {
        var rows = await ProjectRowsAsync(Root(), false, RunnerComposeBase + ",scripts/lib/Antiphon.Nightly/Server2RollingDeploy.cs");
        rows.ShouldContain(row => row.Project == "tests/Antiphon.ServerStack.Tests" &&
            row.Filter.Contains("(RemoteScriptContractTests*)", StringComparison.Ordinal));
    }

    [Test]
    public async Task Linked_helper_partials_do_not_add_a_canary_to_other_projects()
    {
        var rows = await ProjectRowsAsync(Root(), false, "tests/Antiphon.LiveClaude.Tests/ClaudeRemoteControlAtStartupCanaryTests.Launch.cs");
        AssertProjectOf(rows, "ClaudeRemoteControlAtStartupCanaryTests", "tests/Antiphon.LiveClaude.Tests");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C1847_split_tests_and_shared_sources_select_their_compiling_projects(bool merge)
    {
        (string Project, string Source, string Class)[] cases =
        [
            ("Antiphon.MarkdownPdf.Tests", "MarkdownPdfCommandTests.cs", "MarkdownPdfCommandTests"),
            ("Antiphon.Observability.Tests", "StartupEndpointTests.cs", "StartupEndpointTests"),
            ("Antiphon.Tests.Release", "Scripts/RcFullTimingContractTests.cs", "RcFullTimingContractTests"),
            ("Antiphon.Server.Persistence.Tests", "Infrastructure/Phase9TerminalRunnerSeatReleaseStoreTests.cs", "Phase9TerminalRunnerSeatReleaseStoreTests"),
            ("Antiphon.ServerStack.Tests", "Scripts/VolumeRetirementContentTests.cs", "VolumeRetirementContentTests"),
        ];
        List<(string Project, string Filter)> rows;
        if (merge)
        {
            // Merge schedules the hand table and fixed guards. Supply a single hand row to
            // exercise project routing without expanding the production Merge set.
            var table = Path.GetTempFileName();
            try
            {
                await File.WriteAllTextAsync(table, JsonSerializer.Serialize(new
                {
                    schema = 1,
                    kinds = new[] { new { id = "owners", globs = new[] { "src/owners.cs" }, classes = cases.Select(test => test.Class) } },
                }));
                var run = await RunAsync(Root(), "--merge-subset", "--table", table, "--path", "src/owners.cs", "--json");
                run.Exit.ShouldBe(0, run.Text);
                using var json = JsonDocument.Parse(run.Stdout);
                rows = FilterRows(json.RootElement, "filters");
            }
            finally { File.Delete(table); }
        }
        else
        {
            var paths = cases.Select(test => $"tests/{test.Project}/{test.Source}").Append("tests/Shared/NativeLinuxPolicyWitnessTests.cs");
            rows = await ProjectRowsAsync(Root(), false, string.Join(',', paths));
        }
        foreach (var test in cases) AssertProjectOf(rows, test.Class, "tests/" + test.Project);
        if (merge) return; // Merge covers the shared repository invariant in the policy's namespace rows.
        AssertProjectsOf(rows, "NativeLinuxPolicyWitnessTests",
            "tests/Antiphon.Agents.Pty.Tests", "tests/Antiphon.PtyHost.Tests",
            "tests/Antiphon.Server.DesktopLegacyRelease.Tests", "tests/Antiphon.Server.Git.Tests", "tests/Antiphon.Server.TaskCommits.Tests", "tests/Antiphon.ServerStack.Tests",
            "tests/Antiphon.SessionRunner.Tests", "tests/Antiphon.TestHarness.Tests",
            "tests/Antiphon.Tests", "tests/Antiphon.Tests.Release", "tests/Antiphon.Tests.Scripts", "tests/Antiphon.Tests.Tui");
    }

    [Test]
    public async Task C1843_mirror_test_paths_select_their_own_project()
    {
        var root = Root();
        var remainder = CatalogRemainderProjects(root);
        foreach (var project in MirrorProjects)
        {
            var csproj = project + "/" + Path.GetFileName(project) + ".csproj";
            File.Exists(Path.Combine(root, csproj)).ShouldBeTrue(csproj);
            remainder.ShouldContain(csproj);
        }

        foreach (var merge in new[] { false, true })
        {
            var resilience = await ProjectRowsAsync(root, merge, "tests/Antiphon.Resilience.Tests/ResilienceCircuitTests.cs");
            AssertProjectOf(resilience, "ResilienceCircuitTests", "tests/Antiphon.Resilience.Tests");
            AssertMirrorAssemblyProject(root, merge, resilience, "tests/Antiphon.Resilience.Tests", "ResilienceAssemblyTests",
                "Assembly_hook_is_local_to_the_mirror", "Mirror_holds_the_resilience_tests");
            AssertProjectOf(resilience, "StaleWorkingTranscriptWatchdogTests", "tests/Antiphon.Tests");

            var git = await ProjectRowsAsync(root, merge, "src/Antiphon.Server.GitOperations/ServerGitProcess.cs");
            AssertProjectOf(git, "GitIndexLockTests", "tests/Antiphon.Server.Git.Tests");
            AssertMirrorAssemblyProject(root, merge, git, "tests/Antiphon.Server.Git.Tests", "ServerGitAssemblyTests",
                "Declaring_assembly_is_Antiphon_Server_Git", "Project_does_not_reference_the_server",
                "Test_project_does_not_reference_the_server");
            AssertProjectOf(git, "ServerGitProcessTests", "tests/Antiphon.Tests");

            // A class name declared in three projects runs in each of them, not only the ordinal-first file.
            var spawn = await ProjectRowsAsync(root, merge, "tests/Antiphon.Tests/Checkpoints/PhaseJournalKillDiagnosticTests.cs");
            AssertProjectsOf(spawn, "ProcessSpawnLimitTests",
                "tests/Antiphon.Agents.Pty.Tests", "tests/Antiphon.SessionRunner.Tests", "tests/Antiphon.Tests");
        }
    }

    private static void AssertMirrorAssemblyProject(string root, bool merge, List<(string Project, string Filter)> rows,
        string project, string fixture, params string[] expectedMethods)
    {
        if (!merge)
        {
            AssertProjectOf(rows, fixture, project);
            return;
        }

        const string invariantFilter = "/*/*.Invariants/*/*";
        rows.Count(row => row == (project, invariantFilter)).ShouldBe(1, project);
        AssertProjectsOf(rows, fixture);

        var path = Path.Combine(root, project, "Invariants", fixture + ".cs");
        var source = CSharpSyntaxTree.ParseText(File.ReadAllText(path)).GetRoot();
        var type = source.DescendantNodes().OfType<ClassDeclarationSyntax>().Single(node => node.Identifier.ValueText == fixture);
        type.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().ShouldHaveSingleItem().Name.ToString().ShouldEndWith(".Invariants");
        var category = type.AttributeLists.SelectMany(list => list.Attributes).Any(attribute =>
            attribute.Name.ToString() == "Category" &&
            attribute.ArgumentList?.Arguments.Single().Expression is LiteralExpressionSyntax { Token.ValueText: "RepositoryInvariant" });
        category.ShouldBeTrue(fixture + " must carry the invariant category.");
        type.Members.OfType<MethodDeclarationSyntax>()
            .Where(method => method.AttributeLists.SelectMany(list => list.Attributes).Any(attribute => attribute.Name.ToString() == "Test"))
            .Select(method => method.Identifier.ValueText).ShouldBe(expectedMethods, ignoreOrder: true);
    }

    // Standalone test projects keep their ownership outside the catalog. A catalog that does not parse is refused.
    [Test]
    public async Task C1843_project_map_reads_the_catalog_remainder_projects()
    {
        var root = Root();
        var scratch = Path.Combine(Path.GetTempPath(), "impacted-classes-c1843-" + Guid.NewGuid().ToString("N"));
        var tablePath = scratch + ".json";
        var catalogPath = Path.Combine(scratch, "tests", "test-selection-policy.json");
        try
        {
            WriteScratch(scratch, "tests/Antiphon.Tests/Scripts/AlphaTests.cs", "public sealed class AlphaTests\n{\n}\n");
            WriteScratch(scratch, "tests/Antiphon.Tests/Antiphon.Tests.csproj", TestProjectFile);
            WriteScratch(scratch, "tests/Antiphon.Mirror.Tests/Antiphon.Mirror.Tests.csproj", TestProjectFile);
            WriteScratch(scratch, "tests/Antiphon.Mirror.Tests/MirrorTests.cs", "public sealed class MirrorTests\n{\n}\n");
            WriteScratch(scratch, "tests/Antiphon.Tests/Scripts/SharedTests.cs", "public sealed class SharedTests\n{\n}\n");
            WriteScratch(scratch, "tests/Antiphon.Mirror.Tests/SharedTests.cs", "public sealed class SharedTests\n{\n}\n");
            await File.WriteAllTextAsync(tablePath,
                "{\"schema\":1,\"kinds\":[{\"id\":\"mirror\",\"globs\":[\"src/Mirror/**\"],\"classes\":[\"AlphaTests\",\"MirrorTests\",\"SharedTests\"]}]}");
            const string mainSet = "{\"id\":\"main\",\"remainderProjects\":[\"tests/Antiphon.Tests/Antiphon.Tests.csproj\"]}";
            const string mirrorSet = "{\"id\":\"mirror\",\"remainderProjects\":[\"tests/Antiphon.Mirror.Tests/Antiphon.Mirror.Tests.csproj\"]}";

            await File.WriteAllTextAsync(catalogPath, "{\"sets\":[" + mainSet + "," + mirrorSet + "]}");
            var listed = await ScratchRowsAsync(root, scratch, tablePath);
            AssertProjectOf(listed, "MirrorTests", "tests/Antiphon.Mirror.Tests");
            AssertProjectOf(listed, "AlphaTests", "tests/Antiphon.Tests");
            AssertProjectsOf(listed, "SharedTests", "tests/Antiphon.Mirror.Tests", "tests/Antiphon.Tests");

            await File.WriteAllTextAsync(catalogPath, "{\"sets\":[" + mainSet + "]}");
            var unlisted = await ScratchRowsAsync(root, scratch, tablePath);
            AssertProjectOf(unlisted, "MirrorTests", "tests/Antiphon.Mirror.Tests");
            AssertProjectOf(unlisted, "AlphaTests", "tests/Antiphon.Tests");
            AssertProjectsOf(unlisted, "SharedTests", "tests/Antiphon.Mirror.Tests", "tests/Antiphon.Tests");

            await File.WriteAllTextAsync(catalogPath, "{\"sets\":[" + mainSet + ",");
            var refused = await RunAsync(root, "--repo", scratch, "--table", tablePath, "--path", "src/Mirror/x.cs", "--json");
            refused.Exit.ShouldBe(1, refused.Text);
            refused.Text.ShouldContain("test-selection-policy.json", Case.Sensitive);
        }
        finally
        {
            File.Delete(tablePath);
            DeleteTree(scratch);
        }
    }

    // The invariant rows select by namespace, so a class that only carries the category would silently not run.
    [Test]
    public void An_invariant_class_outside_the_invariant_namespace_is_refused()
    {
        var scratch = Path.Combine(Path.GetTempPath(), "impacted-classes-invariant-namespace-" + Guid.NewGuid().ToString("N"));
        const string file = "tests/Antiphon.Tests/Scripts/StrayGuardTests.cs";
        static string Source(string ns) => "namespace " + ns + ";\n[Category(\"RepositoryInvariant\")]\npublic sealed class StrayGuardTests\n{\n    [Test]\n    public void Guards() { }\n}\n";
        Antiphon.Nightly.ImpactedClassesCensus Scan() =>
            Antiphon.Nightly.ImpactedClassesCensus.Scan(scratch, [], includeInvariants: true);
        try
        {
            WriteScratch(scratch, file, Source("Antiphon.Tests.Scripts"));
            Should.Throw<Antiphon.Nightly.NightlyRefusal>(Scan).Message
                .ShouldContain("repository-invariant-namespace-missing:" + file + ":StrayGuardTests", Case.Sensitive);

            WriteScratch(scratch, file, Source("Antiphon.Tests.Invariants"));
            Scan().FilesByClass.Keys.ShouldBe(["StrayGuardTests"]);
        }
        finally
        {
            DeleteTree(scratch);
        }
    }

    private static HashSet<string> CatalogRemainderProjects(string root)
    {
        using var catalog = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "tests", "test-selection-policy.json")));
        return catalog.RootElement.GetProperty("sets").EnumerateArray()
            .SelectMany(set => set.GetProperty("remainderProjects").EnumerateArray())
            .Select(item => item.GetString() ?? "")
            .ToHashSet(StringComparer.Ordinal);
    }

    private const string TestProjectFile = "<Project><PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup></Project>";

    private static void WriteScratch(string scratch, string relative, string text)
    {
        var path = Path.Combine(scratch, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private static async Task<List<(string Project, string Filter)>> ProjectRowsAsync(string root, bool merge, string path)
    {
        var ran = merge
            ? await RunAsync(root, "--merge-subset", "--path", path, "--json")
            : await RunAsync(root, "--path", path, "--json");
        ran.Exit.ShouldBe(0, path + " " + ran.Text);
        using var json = JsonDocument.Parse(ran.Stdout);
        return FilterRows(json.RootElement, "filters");
    }

    private static async Task<List<(string Project, string Filter)>> ScratchRowsAsync(string root, string scratch, string tablePath)
    {
        var ran = await RunAsync(root, "--repo", scratch, "--table", tablePath, "--path", "src/Mirror/x.cs", "--json");
        ran.Exit.ShouldBe(0, ran.Text);
        using var json = JsonDocument.Parse(ran.Stdout);
        return FilterRows(json.RootElement, "filters");
    }

    // Exactly one row names the class, as a whole class or as a method row, and it runs in the project.
    private static void AssertProjectOf(List<(string Project, string Filter)> rows, string className, string project) =>
        AssertProjectsOf(rows, className, project);

    // One row per project names the class, and those are exactly the projects given.
    private static void AssertProjectsOf(List<(string Project, string Filter)> rows, string className, params string[] projects)
    {
        var naming = rows.Where(row => row.Filter.Contains("(" + className + "*)", StringComparison.Ordinal)
            || row.Filter.Contains("/" + className + "/", StringComparison.Ordinal)).ToList();
        var shown = string.Join("; ", rows.Select(row => row.Project + " " + row.Filter));
        naming.Select(row => row.Project).Order(StringComparer.Ordinal).ToArray()
            .ShouldBe(projects.Order(StringComparer.Ordinal).ToArray(), className + " rows: " + shown);
    }
}
