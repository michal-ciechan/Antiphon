using System.Reflection;
using System.Reflection.Emit;
using Antiphon.Tests.Agents;
using Antiphon.Tests.Application;
using Antiphon.Tests.Checkpoints;
using Antiphon.Tests.Scripts;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests;

/// <summary>CARD-0050 S5: non-git process-spawning classes share a 1-wide lane; CARD-1421: git-only classes a 2-4-wide lane; CARD-1747: checkpoint-tool classes a 2-wide lane; CARD-1984: script-model methods a 2-6-wide lane; read-only repository invariants a 2-4-wide reader lane.</summary>
[Category("Unit")]
public class ProcessSpawnLimitTests
{
    [Test]
    public void Caps_concurrent_process_spawning_tests_at_one()
    {
        new ProcessSpawnLimit().Limit.ShouldBe(1);
    }

    [Test]
    public void C1514_Checkpoint_workers_are_separate_from_the_git_lane()
    {
        var matrix = typeof(AgentTaskLandCheckpointMatrixTests);
        Attribute.GetCustomAttribute(matrix, typeof(ParallelLimiterAttribute<GitProcessSpawnLimit>))
            .ShouldNotBeNull("the 41 Git-only cases must use the existing Git lane");
        Attribute.GetCustomAttribute(matrix, typeof(ParallelLimiterAttribute<ProcessSpawnLimit>)).ShouldBeNull();
        var worker = matrix.Assembly.GetType("Antiphon.Tests.Application.AgentTaskLandCheckpointWorkerTests")
            .ShouldNotBeNull("both real worker-death cases need their own strict class");
        Attribute.GetCustomAttribute(worker, typeof(ParallelLimiterAttribute<ProcessSpawnLimit>)).ShouldNotBeNull();
        Attribute.GetCustomAttribute(worker, typeof(ParallelLimiterAttribute<GitProcessSpawnLimit>)).ShouldBeNull();
        const string method = "C665_WorkerDeathKeepsRecordedTreeAcrossActualRegistrationDrop";
        matrix.GetMethod(method).ShouldBeNull();
        worker.GetMethod(method).ShouldNotBeNull()
            .GetCustomAttributes(typeof(ArgumentsAttribute), inherit: true).Length.ShouldBe(2, "both worker cuts remain");
    }

    // A floor, not a census: the strict lane (pty, pwsh, cmd, dotnet worker, fake agents, web host, session runtime).
    private static readonly Type[] StrictClasses =
    [
        typeof(AgentTaskLandPublicationTests),
        typeof(AgentTaskLandVerifierTests),
        typeof(CardReviewServiceIntegrationTests),
        // CARD-1729 phase 7: WorktreeManagerGitIntegrationTests moved to Antiphon.Server.Git.Tests (ServerGitProcessSpawnLimitTests).
        typeof(AgentTaskLandRecoveryTests),
        typeof(AgentTaskLandCheckpointWorkerTests),
        // CARD-1439: LandingAdmissionControlTests and LandingSourceBoundaryControlTests only
        // call the controlled harness, so they are not on this floor. LandingRemovalControlTests
        // still calls the real-git cleanup and removal classes.
        typeof(Antiphon.Tests.Infrastructure.LandingRemovalControlTests),
        typeof(AgentTaskLandStageOutcomeTests),
        typeof(DelegationWorktreeTests),
        typeof(Antiphon.Tests.Infrastructure.WorktreeRemovalAuthorityTests),
        typeof(Antiphon.Tests.Infrastructure.RepositoryMutationLeaseTests),
        typeof(SessionRunnerRuntimeTests),
        // CARD-1729 phase 6: RawPtyAdapterTests, CodexAdapterLocalShellTests and ClaudeAdapterLocalShellTests moved to
        // Antiphon.Tests.Tui, whose TuiProcessSpawnLimitTests holds them on its floor.
        // Herdr/Codex extraction slice 18: CodexAdapterIntegrationTests became CodexRealServiceAdapterTests (real model) and
        // the CodexContractTests round-trip row (stub provider), both in Antiphon.Agents.Codex.Tests.
        typeof(ClaudeAdapterIntegrationTests),
        // Antiphon.Server.AgentTui.Tests checks RunnerProcessProbeTests in its assembly hook.
        typeof(AgentSessionServiceIntegrationTests),
        typeof(SessionMessageQueuePtyIntegrationTests),
        typeof(SessionMessageQueueGrokPtyIntegrationTests),
        typeof(DelegationBriefCeilingPtyTests),
        typeof(GrokDelegateEndToEndTests),
        typeof(SlashCommandMenuReconciliationTests),
        typeof(ClaudeRealCliStubProxyCanaryTests),
        typeof(GrokRealCliStubProxyCanaryTests),
        typeof(CodexProviderEndpointProjectionTests), // slice 18: the real-CLI CodexRealCliStubProxyCanaryTests moved to Antiphon.Agents.Codex.Tests
        // Unit 33: TestDurationTripwireTests runs the tripwire in process (no pwsh child) and left this floor.
        typeof(SessionQueueReceiptPlumbingTests),
        typeof(TaskSupervisionReceiptTests),
        typeof(TestClassificationPolicyTests),
        typeof(TestDbFixtureLazyInitializationTests),
        typeof(CheckCompactionCrashTests),
        typeof(CheckNoteDeliveryHandoffTests),
        // Unit 20: RunCheckpointScriptTests (test-run-checkpoint.ps1) is deleted; its cases run in process (RowVerbTests).
        typeof(Antiphon.Tests.Scripts.BuildSlotScriptTests),
        typeof(Antiphon.Tests.Scripts.NativeLinuxPolicyExecutionTests),
        // W2-nightly S27: NativeLinuxPolicyMatcherParityTests runs in-process (no pwsh child) and left this floor.
        // CARD-1807: no Checkpoints class is listed here. A class in Antiphon.Tests.Checkpoints, a
        // sub-namespace, or a nested class of either joins the strict lane by carrying
        // [SharedCheckoutChild]. The census derives that set from the attributes, and the source walk
        // still requires the marker when the class assigns CheckpointFixtures.RepoRoot to a
        // ProcessStartInfo working directory, including an assignment statement and a call that
        // reaches one (CARD-1810, CARD-1816). The walk follows the namespace, so a class file
        // outside the Checkpoints folder is still named.
        // CARD-1421: git-only, but its stale-lock assertions read the host-wide git census. CARD-1436
        // (master 76cd76fa) stopped counting a git that exits mid-census; a live git older than the lock
        // still counts, so the class stays strict and is not moved (repair task 4721be7c).
        typeof(AgentTaskLandIndexLockTests),
        // CARD-1421 repair (Review b529639c D-1): these three call DirectoryLink.TryCreate, which ran
        // Scripts/Fixtures/directory-link.ps1 through ScriptHarnessProcess on Windows and so started pwsh. Since
        // unit 35 of the 2026-11-22 plan the junction is made in process; they stay strict (a lane move is its own change).
        typeof(Antiphon.Tests.Infrastructure.WorktreeGuardedCleanupTests),
        // AgentTaskLandHoldVisibilityTests moved to Antiphon.Server.LandDelivery.Tests, which checks its limiter in the assembly hook.
        typeof(AgentTaskLandHalfResetWindowsTests),
        // Unit 28 (2026-11-22 plan): TaskCeilingScriptTests runs the delegate command in process (no pwsh child) and left this floor.
        // Unit 64 (2026-11-22 plan): LinuxServerRestartGateTests runs the restart-linux-server command in process (no pwsh child) and left this floor.
    ];

    // CARD-1421 Appendix B: strict-roster classes whose only children are git, in fixture-owned repositories.
    private static readonly Type[] GitOnlyClasses =
    [
        typeof(C0824WorkspaceSlotRoleGateTests),
        typeof(AgentTaskDispatchBaseGuardTests),
        typeof(AgentTaskLandAdmissionTests),
        typeof(AgentTaskLandBoundaryTests),
        typeof(AgentTaskLandCleanupSafetyTests),
        typeof(AgentTaskLandCheckpointMatrixTests),
        typeof(AgentTaskLandConcurrencyTests),
        typeof(AgentTaskLandIdentityMatrixTests),
        typeof(AgentTaskLandPersistenceFailureTests),
        typeof(AgentTaskLandPreparationIdentityTests),
        typeof(AgentTaskLandRemovalMatrixTests),
        typeof(AgentTaskLandTargetRaceTests),
        typeof(AgentTaskLocalMergeSafetyTests),
        typeof(DelegationScopeHoldTests),
        // CARD-1729 phase 7: GitDiffSpikeTests moved to Antiphon.Server.Git.Tests; ServerGitProcessSpawnLimitTests holds its row.
        typeof(LandSourceIdentityTests),
        typeof(Antiphon.Tests.Infrastructure.LandingGitTests),
    ];

    // CARD-1984: a floor, not a census. The limiter is method-level. S1 is HostJq; S2 adds the Rolling trio.
    private static readonly Type[] ScriptModelClasses =
    [
        typeof(Antiphon.Tests.Scripts.HostJqPrerequisiteScriptTests),
        typeof(Antiphon.Tests.Scripts.RollingProductionMountTests),
        typeof(Antiphon.Tests.Scripts.RollingVolumeRecycleCensusChurnTests),
        typeof(Antiphon.Tests.Scripts.RollingVolumeRecycleScriptTests),
        // Its only children are git (the seeded repositories and the HEAD and restore drift), each in the case's own
        // repository; the row and validate verbs run in process (unit 20). No port, no change to this process's directory,
        // and no file this process wrote is exec'd.
        typeof(Antiphon.Tests.Scripts.RunCheckpointSourceScriptTests),
    ];

    [Test]
    public void Process_spawning_classes_carry_the_limiter()
    {
        foreach (var type in StrictClasses)
        {
            Attribute.GetCustomAttribute(type, typeof(ParallelLimiterAttribute<ProcessSpawnLimit>))
                .ShouldNotBeNull($"{type.Name} must carry [ParallelLimiter<ProcessSpawnLimit>]");
        }
    }

    // CARD-1439: confirmed to start no child. The landing wrappers only call the controlled
    // harness (ControlledLandingGit). The migration class uses the in-process EF migrator.
    private static readonly (string Relative, string Name)[] SpawnFreeClasses =
    [
        ("Infrastructure/LandingAdmissionControlTests.cs", "LandingAdmissionControlTests"),
        ("Infrastructure/LandingSourceBoundaryControlTests.cs", "LandingSourceBoundaryControlTests"),
        // W2-nightly S11: the launch-budget cases plan in-process (NightlyTestsPlan); no pwsh harness child.
        ("Invariants/C1514LandingSplitBudgetTests.cs", "C1514LandingSplitBudgetTests"),
        // W2 slice S21: the live lane's run and outcome cases run in process (Antiphon.LiveLane); no pwsh harness child.
        ("Scripts/LiveLaneRunnerTests.cs", "LiveLaneRunnerTests"),
        ("Scripts/LiveLaneOutcomeTests.cs", "LiveLaneOutcomeTests"),
        // Unit 64: the CARD-1745 gate and the CARD-1775 deploy witnesses run their commands in process; no pwsh or git child.
        ("Scripts/LinuxServerRestartGateTests.cs", "LinuxServerRestartGateTests"),
        ("Infrastructure/Server2ProductionServerContractTests.cs", "Server2ProductionServerContractTests"),
        ("Infrastructure/C1744G1DesktopWinComposeTests.cs", "C1744G1DesktopWinComposeTests"),
    ];

    [Test]
    public void C1439_spawn_free_classes_carry_no_limiter()
    {
        var misses = new List<string>();
        foreach (var (relative, name) in SpawnFreeClasses)
        {
            var path = Path.Combine(CheckpointFixtures.RepoRoot, "tests", "Antiphon.Tests", relative);
            misses.AddRange(SpawnFreeLimiterMisses(File.ReadAllText(path), name));
        }

        misses.ShouldBeEmpty(string.Join(Environment.NewLine, misses));
    }

    [Test]
    public void C1439_spawn_free_check_rejects_a_limiter_that_is_still_present()
    {
        const string stillLimited = """
            namespace Example;
            [Category("Unit")]
            [ParallelLimiter<ProcessSpawnLimit>]
            public sealed class StillLimitedTests
            {
            }
            """;
        const string unlimited = """
            namespace Example;
            [Category("Unit")]
            public sealed class UnlimitedTests
            {
            }
            """;
        var misses = SpawnFreeLimiterMisses(stillLimited, "StillLimitedTests");
        misses.Count.ShouldBe(1, string.Join(Environment.NewLine, misses));
        misses[0].ShouldContain("StillLimitedTests");
        SpawnFreeLimiterMisses(unlimited, "UnlimitedTests").ShouldBeEmpty();
    }

    internal static List<string> SpawnFreeLimiterMisses(string source, string className)
    {
        var misses = new List<string>();
        var marker = "class " + className;
        var at = source.IndexOf(marker, StringComparison.Ordinal);
        if (at < 0)
        {
            misses.Add(className + " declaration was not found");
            return misses;
        }

        var head = Math.Max(0, at - 800);
        var prelude = source[head..at];
        var cut = Math.Max(
            prelude.LastIndexOf('}'),
            prelude.LastIndexOf("namespace", StringComparison.Ordinal));
        if (cut >= 0)
            prelude = prelude[(cut + 1)..];
        if (prelude.Contains("[ParallelLimiter<", StringComparison.Ordinal))
            misses.Add(className + " starts no process and must not carry [ParallelLimiter<");
        return misses;
    }

    [Test]
    [Arguments(1)]
    [Arguments(2)]
    [Arguments(4)]
    [Arguments(6)]
    [Arguments(8)]
    [Arguments(64)]
    public void Git_lane_limit_is_bounded_between_two_and_four_by_default(int processorCount)
    {
        var limit = GitProcessSpawnLimit.Resolve(processorCount, null);
        limit.ShouldBe(Math.Clamp(processorCount / 2, 2, 4));
        limit.ShouldBeInRange(2, 4);
        new GitProcessSpawnLimit().Limit.ShouldBeInRange(1, 8);
    }

    [Test]
    [Arguments("1", 1)]
    [Arguments("3", 3)]
    [Arguments("8", 8)]
    [Arguments("9", 8)]
    [Arguments("0", 1)]
    [Arguments(" 2 ", 2)]
    [Arguments("garbage", 3)]
    [Arguments("", 3)]
    public void Git_lane_limit_honours_the_override(string env, int expected)
    {
        GitProcessSpawnLimit.Resolve(6, env).ShouldBe(expected);
    }

    [Test]
    public void Git_only_classes_carry_the_git_limiter()
    {
        foreach (var type in GitOnlyClasses)
        {
            Attribute.GetCustomAttribute(type, typeof(ParallelLimiterAttribute<GitProcessSpawnLimit>))
                .ShouldNotBeNull($"{type.Name} must carry [ParallelLimiter<GitProcessSpawnLimit>]");
        }
    }

    // A floor, not a census: repository invariants whose children only read (RepositoryReaderSpawnLimit).
    private static readonly Type[] RepositoryReaderClasses =
    [
        typeof(Antiphon.Tests.Invariants.C1729LayeringGuardTests),
        typeof(Antiphon.Tests.Invariants.HistoricalCheckpointCaseSelectionTests),
        typeof(Antiphon.Tests.Invariants.IncrementalSelectionSoundnessInvariantTests),
        typeof(Antiphon.Tests.Invariants.LandNonCodeSkipInvariantTests),
    ];

    private static readonly (Type Type, string Method)[] RepositoryReaderMethods =
    [
        (typeof(Antiphon.Tests.Invariants.GrokRunnerImageContractTests), "Image_version_row_accepts_only_the_successful_qualified_version"),
        (typeof(Antiphon.Tests.Invariants.PlanCheckpointClassSelectionGuardTests), "C2082_Repository_readers_belong_to_the_invariant_namespace"),
    ];

    [Test]
    [Arguments(1, 2)]
    [Arguments(4, 2)]
    [Arguments(8, 2)]
    [Arguments(12, 3)]
    [Arguments(16, 4)]
    [Arguments(20, 4)]
    [Arguments(64, 4)]
    public void Repository_reader_lane_limit_is_a_quarter_of_the_processors_between_two_and_four(int processorCount, int expected)
    {
        RepositoryReaderSpawnLimit.Resolve(processorCount, null).ShouldBe(expected);
        new RepositoryReaderSpawnLimit().Limit.ShouldBeInRange(1, 8);
    }

    [Test]
    [Arguments("1", 1)]
    [Arguments("3", 3)]
    [Arguments("8", 8)]
    [Arguments("9", 8)]
    [Arguments("0", 1)]
    [Arguments(" 2 ", 2)]
    [Arguments("garbage", 4)]
    [Arguments("", 4)]
    public void Repository_reader_lane_limit_honours_the_override(string env, int expected)
    {
        RepositoryReaderSpawnLimit.Resolve(20, env).ShouldBe(expected);
    }

    [Test]
    public void Repository_reader_classes_and_methods_carry_the_reader_limiter()
    {
        foreach (var type in RepositoryReaderClasses)
        {
            ClassLanes(type).ShouldBe([nameof(RepositoryReaderSpawnLimit)], $"{type.Name} must carry only [ParallelLimiter<RepositoryReaderSpawnLimit>]");
        }
        foreach (var (type, name) in RepositoryReaderMethods)
        {
            var method = type.GetMethod(name).ShouldNotBeNull($"{type.Name}.{name}");
            MethodLanes(method).ShouldBe([nameof(RepositoryReaderSpawnLimit)], $"{type.Name}.{name} must carry only [ParallelLimiter<RepositoryReaderSpawnLimit>]");
        }
    }

    /// <summary>The reader lane is for repository invariants: every class or method on it is in Antiphon.Tests.Invariants,
    /// carries [Category("RepositoryInvariant")], and is on no other lane (a method on it sits in a class with no lane).</summary>
    [Test]
    public void Repository_reader_lane_holds_only_repository_invariants()
    {
        var misses = new List<string>();
        foreach (var type in LoadableTypes(typeof(ProcessSpawnLimitTests).Assembly).Where(type => !type.IsNested))
        {
            var classLanes = ClassLanes(type);
            var readerMethods = type.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.DeclaredOnly)
                .Where(method => MethodLanes(method).Contains(nameof(RepositoryReaderSpawnLimit)))
                .ToList();
            if (!classLanes.Contains(nameof(RepositoryReaderSpawnLimit)) && readerMethods.Count == 0)
                continue;
            if (type.Namespace != "Antiphon.Tests.Invariants")
                misses.Add(type.FullName + " is on the reader lane outside Antiphon.Tests.Invariants");
            var invariant = type.GetCustomAttributes<CategoryAttribute>(inherit: true).Any(category => category.Category == "RepositoryInvariant");
            if (!invariant)
                misses.Add(type.FullName + " is on the reader lane without [Category(\"RepositoryInvariant\")]");
            if (classLanes.Count > 1)
                misses.Add(type.FullName + " carries " + string.Join(" and ", classLanes));
            foreach (var method in readerMethods)
            {
                var others = classLanes.Concat(MethodLanes(method).Where(lane => lane != nameof(RepositoryReaderSpawnLimit))).ToList();
                if (others.Count > 0)
                    misses.Add(type.FullName + "." + method.Name + " is on the reader lane beside " + string.Join(" and ", others));
            }
        }

        misses.ShouldBeEmpty(string.Join(Environment.NewLine, misses));
    }

    [Test]
    [Arguments(0, 2)]
    [Arguments(1, 2)]
    [Arguments(2, 2)]
    [Arguments(4, 2)]
    [Arguments(7, 2)]
    [Arguments(8, 3)]
    [Arguments(10, 3)]
    [Arguments(11, 3)]
    [Arguments(16, 3)]
    [Arguments(24, 3)]
    [Arguments(64, 3)]
    public void Checkpoint_tool_lane_limit_scales_three_per_eight_processors(int processorCount, int expected)
    {
        var limit = CheckpointToolSpawnLimit.Resolve(processorCount, null);
        limit.ShouldBe(expected);
        limit.ShouldBeInRange(CheckpointToolSpawnLimit.DefaultMinimum, CheckpointToolSpawnLimit.DefaultMaximum);
        new CheckpointToolSpawnLimit().Limit.ShouldBeInRange(
            CheckpointToolSpawnLimit.MinimumLimit, CheckpointToolSpawnLimit.MaximumLimit);
    }

    [Test]
    [Arguments("1", 1)]
    [Arguments("2", 2)]
    [Arguments("4", 4)]
    [Arguments("5", 4)]
    [Arguments("0", 1)]
    [Arguments(" 3 ", 3)]
    [Arguments("garbage", 3)]
    [Arguments("", 3)]
    public void Checkpoint_tool_lane_limit_honours_the_override(string env, int expected)
    {
        CheckpointToolSpawnLimit.Resolve(24, env).ShouldBe(expected);
    }

    // Group-110 round 7: the checkpoint git lane is 2 wide unless overridden, clamped to 1-4.
    [Test]
    [Arguments(null, 2)]
    [Arguments("", 2)]
    [Arguments("garbage", 2)]
    [Arguments("1", 1)]
    [Arguments("3", 3)]
    [Arguments(" 4 ", 4)]
    [Arguments("5", 4)]
    [Arguments("0", 1)]
    [Arguments("-2", 1)]
    public void Checkpoint_git_lane_limit_defaults_to_two_and_clamps_the_override(string? env, int expected)
    {
        CheckpointGitSpawnLimit.Resolve(env).ShouldBe(expected);
        CheckpointGitSpawnLimit.DefaultLimit.ShouldBe(2);
        new CheckpointGitSpawnLimit().Limit.ShouldBeInRange(CheckpointGitSpawnLimit.MinimumLimit, CheckpointGitSpawnLimit.MaximumLimit);
    }

    [Test]
    public void Checkpoint_tool_classes_carry_their_own_limiter()
    {
        var misses = CheckpointLimiterMisses(CheckpointCensusAssembly.All.SelectMany(LoadableTypes), out var limited);
        limited.ShouldBeGreaterThan(0, "the Checkpoints namespace has process-limited classes");
        SharedCheckoutCheckpointClasses().ShouldNotBeEmpty("Checkpoints classes that start a child in the shared checkout carry [SharedCheckoutChild]");
        misses.ShouldBeEmpty(string.Join(Environment.NewLine, misses));
    }

    // CARD-1807: the census reads only attributes, so a negative fixture is a type emitted in memory with
    // the attributes a new Checkpoints class would carry. None of these types is in the test assembly.
    [Test]
    public void C1807_strict_checkpoint_class_without_the_marker_is_named_with_the_fix()
    {
        var type = FakeClass(CheckpointsNamespace, "UnmarkedStrictTests", typeof(ProcessSpawnLimit), marked: false);
        var misses = CheckpointLimiterMisses([type], out _);
        misses.ShouldContain(
            line => line.Contains(type.FullName!, StringComparison.Ordinal) && line.Contains("[SharedCheckoutChild]", StringComparison.Ordinal),
            string.Join(Environment.NewLine, misses));
        misses.Count.ShouldBe(1, string.Join(Environment.NewLine, misses));
    }

    [Test]
    public void C1807_new_marked_strict_class_passes_without_a_roster_entry()
    {
        var type = FakeClass(CheckpointsNamespace, "MarkedStrictTests", typeof(ProcessSpawnLimit), marked: true);
        var misses = CheckpointLimiterMisses([type], out var limited);
        limited.ShouldBe(1);
        misses.ShouldBeEmpty(string.Join(Environment.NewLine, misses));
    }

    [Test]
    public void C1807_new_tool_class_passes_without_a_roster_entry()
    {
        var type = FakeClass(CheckpointsNamespace, "ToolLaneTests", typeof(CheckpointToolSpawnLimit), marked: false);
        var misses = CheckpointLimiterMisses([type], out var limited);
        limited.ShouldBe(1);
        misses.ShouldBeEmpty(string.Join(Environment.NewLine, misses));
    }

    [Test]
    public void C1807_marker_on_a_tool_class_is_named()
    {
        var type = FakeClass(CheckpointsNamespace, "MarkedToolTests", typeof(CheckpointToolSpawnLimit), marked: true);
        var misses = CheckpointLimiterMisses([type], out _);
        misses.ShouldContain(
            line => line.Contains(type.FullName!, StringComparison.Ordinal)
                && line.Contains("[SharedCheckoutChild]", StringComparison.Ordinal)
                && line.Contains("must not carry [ParallelLimiter<CheckpointToolSpawnLimit>]", StringComparison.Ordinal),
            string.Join(Environment.NewLine, misses));
    }

    // Group-110 round 7: the checkpoint git lane is a lane of its own, never beside another one or on a marked class.
    [Test]
    public void Checkpoint_git_lane_class_passes_alone()
    {
        var type = FakeLanes(CheckpointsNamespace, "GitLaneTests", [typeof(CheckpointGitSpawnLimit)], marked: false);
        CheckpointLimiterMisses([type], out var limited).ShouldBeEmpty();
        limited.ShouldBe(1);
    }

    [Test]
    [Arguments(typeof(CheckpointToolSpawnLimit), "CheckpointToolSpawnLimit")]
    [Arguments(typeof(ProcessSpawnLimit), "ProcessSpawnLimit")]
    public void Checkpoint_git_lane_beside_another_lane_is_named(Type other, string otherName)
    {
        var type = FakeLanes(CheckpointsNamespace, "GitAndOtherTests", [typeof(CheckpointGitSpawnLimit), other], marked: false);
        var misses = CheckpointLimiterMisses([type], out _);
        misses.ShouldContain(
            line => line.Contains(type.FullName!, StringComparison.Ordinal)
                && line.Contains("CheckpointGitSpawnLimit", StringComparison.Ordinal)
                && line.Contains("beside " + otherName, StringComparison.Ordinal),
            string.Join(Environment.NewLine, misses));
    }

    [Test]
    public void Checkpoint_git_lane_on_a_marked_class_is_named()
    {
        var type = FakeLanes(CheckpointsNamespace, "MarkedGitTests", [typeof(CheckpointGitSpawnLimit)], marked: true);
        var misses = CheckpointLimiterMisses([type], out _);
        misses.ShouldContain(
            line => line.Contains(type.FullName!, StringComparison.Ordinal)
                && line.Contains("must not be on the checkpoint git lane", StringComparison.Ordinal),
            string.Join(Environment.NewLine, misses));
    }

    private static Type FakeLanes(string ns, string name, Type[] limits, bool marked)
    {
        var module = AssemblyBuilder
            .DefineDynamicAssembly(new AssemblyName("GitLaneCensusFake" + Guid.NewGuid().ToString("N")), AssemblyBuilderAccess.RunAndCollect)
            .DefineDynamicModule("GitLaneCensusFake");
        var builder = module.DefineType(ns + "." + name, TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Class);
        for (var i = 0; i < limits.Length; i++)
            ApplyCensusAttributes(builder, limits[i], marked && i == 0);
        var type = builder.CreateType();
        foreach (var limit in limits)
            HasSpawnLimiter(type, limit).ShouldBeTrue(limit.Name);
        return type;
    }

    [Test]
    public void C1807_marker_without_the_strict_limiter_is_named()
    {
        var type = FakeClass(CheckpointsNamespace, "MarkedUnlimitedTests", limit: null, marked: true);
        var misses = CheckpointLimiterMisses([type], out _);
        misses.ShouldContain(
            line => line.Contains(type.FullName!, StringComparison.Ordinal)
                && line.Contains("[SharedCheckoutChild]", StringComparison.Ordinal)
                && line.Contains("must keep [ParallelLimiter<ProcessSpawnLimit>]", StringComparison.Ordinal),
            string.Join(Environment.NewLine, misses));
        misses.Count.ShouldBe(1, string.Join(Environment.NewLine, misses));
    }

    [Test]
    public void C1807_marker_outside_the_checkpoints_namespace_is_named()
    {
        var type = FakeClass("Antiphon.Tests.Application", "MarkedElsewhereTests", typeof(ProcessSpawnLimit), marked: true);
        var misses = CheckpointLimiterMisses([type], out _);
        misses.ShouldContain(
            line => line.Contains(type.FullName!, StringComparison.Ordinal) && line.Contains("[SharedCheckoutChild]", StringComparison.Ordinal),
            string.Join(Environment.NewLine, misses));
    }

    // Of the seven classes the old roster named, the source walk must still find these, and every class it finds keeps
    // the marker and the strict limiter. Unit 20 of the 2026-11-22 plan moved the other five off a ProcessStartInfo in the
    // checkout: their run-checkpoint.ps1 and validate-checkpoint-receipt.ps1 children became the row and validate verbs in
    // process. CheckpointRepeatBuildIsolationTests keeps its marker by hand (its real leg's row verb builds in the
    // checkout through the ProcessDriver, which the walk does not see); PhaseJournalKillDiagnosticTests starts no child.
    // Group-110 round 26: CheckpointSourceExecutionTests had kept its hand marker and the strict lane since unit 20 although
    // its validators had become Program.RunAsync calls; its only children are `git init` in temp roots, so it is unlimited.
    private static readonly string[] SharedCheckoutFloor =
    [
        "Antiphon.Tests.Checkpoints.CheckpointRepeatHostTests",
        "Antiphon.Tests.Checkpoints.RerunFilterHostTests",
    ];

    [Test]
    public void C1810_shared_checkout_source_keeps_marker_and_strict_limiter()
    {
        // Group-110 round 16: the contract classes of the namespace compile from the contracts project's own folder.
        var starters = SharedCheckoutSourceCensus.ClassesStartingInSharedCheckout(CheckpointSourceDirectories);
        foreach (var name in SharedCheckoutFloor)
            starters.ShouldContain(name);
        var misses = new List<string>();
        foreach (var name in starters)
        {
            var type = CheckpointCensusAssembly.All.Select(assembly => assembly.GetType(name)).FirstOrDefault(found => found is not null);
            if (type is null
                || !IsSharedCheckoutChild(type)
                || !HasSpawnLimiter(type, typeof(ProcessSpawnLimit))
                || HasSpawnLimiter(type, typeof(CheckpointToolSpawnLimit)))
            {
                misses.Add(name + " assigns CheckpointFixtures.RepoRoot to a ProcessStartInfo working directory"
                    + " and must carry [SharedCheckoutChild] and [ParallelLimiter<ProcessSpawnLimit>]");
            }
        }

        misses.ShouldBeEmpty(string.Join(Environment.NewLine, misses));
    }

    [Test]
    public void C1810_process_start_working_directory_is_the_shared_checkout_use()
    {
        const string source = """
            namespace Antiphon.Tests.Checkpoints;
            [Category("Unit")]
            public sealed class BareSharedTests
            {
                private static readonly string Root = CheckpointFixtures.RepoRoot;
                private static void Run()
                {
                    var psi = new ProcessStartInfo("dotnet") { WorkingDirectory = CheckpointFixtures.RepoRoot };
                    var qualified = new System.Diagnostics.ProcessStartInfo("pwsh") { WorkingDirectory = Root };
                    _ = (psi, qualified);
                }
            }
            """;
        SharedCheckoutSourceCensus.ClassesIn(source).ShouldBe(["Antiphon.Tests.Checkpoints.BareSharedTests"]);
    }

    [Test]
    public void C1810_repo_root_read_or_other_working_directory_is_not_that_use()
    {
        const string source = """
            namespace Antiphon.Tests.Checkpoints;
            [Category("Unit")]
            public sealed class ReadsRootTests
            {
                private static void Run()
                {
                    var path = Path.Combine(CheckpointFixtures.RepoRoot, "scripts", "build-slot.ps1");
                    var request = new SchedulerRequest { WorkingDirectory = CheckpointFixtures.RepoRoot };
                    var root = Path.GetTempPath();
                    var other = new ProcessStartInfo("pwsh") { WorkingDirectory = root };
                    var text = new ProcessStartInfo("pwsh") { WorkingDirectory = CheckpointFixtures.RepoRoot.ToString() };
                    _ = (path, request, other, text);
                }
            }
            """;
        SharedCheckoutSourceCensus.ClassesIn(source).ShouldBeEmpty();
    }

    [Test]
    public void C1816_assignment_statement_working_directory_is_the_shared_checkout_use()
    {
        const string statement = """
            namespace Antiphon.Tests.Checkpoints;
            public sealed class StatementTests
            {
                private static void Run()
                {
                    var psi = new ProcessStartInfo("dotnet");
                    psi.WorkingDirectory = CheckpointFixtures.RepoRoot;
                }
            }
            """;
        const string alias = """
            namespace Antiphon.Tests.Checkpoints;
            public sealed class AliasTests
            {
                private static readonly string Root = CheckpointFixtures.RepoRoot;
                private static void Run()
                {
                    var psi = new ProcessStartInfo("dotnet");
                    psi.WorkingDirectory = Root;
                }
            }
            """;
        const string startInfo = """
            namespace Antiphon.Tests.Checkpoints;
            public sealed class StartInfoTests
            {
                private static void Run()
                {
                    var process = new Process();
                    process.StartInfo.WorkingDirectory = CheckpointFixtures.RepoRoot;
                }
            }
            """;
        const string other = """
            namespace Antiphon.Tests.Checkpoints;
            [Category("Unit")]
            public sealed class OtherAssignmentTests
            {
                private static void Run()
                {
                    var request = new SchedulerRequest();
                    request.WorkingDirectory = CheckpointFixtures.RepoRoot;
                    var psi = new ProcessStartInfo("pwsh");
                    psi.WorkingDirectory = Path.GetTempPath();
                }
            }
            """;
        SharedCheckoutSourceCensus.ClassesIn(statement).ShouldBe(["Antiphon.Tests.Checkpoints.StatementTests"]);
        SharedCheckoutSourceCensus.ClassesIn(alias).ShouldBe(["Antiphon.Tests.Checkpoints.AliasTests"]);
        SharedCheckoutSourceCensus.ClassesIn(startInfo).ShouldBe(["Antiphon.Tests.Checkpoints.StartInfoTests"]);
        SharedCheckoutSourceCensus.ClassesIn(other).ShouldBeEmpty();
    }

    [Test]
    public void C1816_call_to_a_shared_checkout_helper_is_the_shared_checkout_use()
    {
        const string direct = """
            namespace Antiphon.Tests.Checkpoints;
            public static class DirectHelper
            {
                public static void Run()
                {
                    var psi = new ProcessStartInfo("pwsh") { WorkingDirectory = CheckpointFixtures.RepoRoot };
                }
            }
            public sealed class DirectCallerTests
            {
                private static void Go() { DirectHelper.Run(); }
            }
            public sealed class DirectIdleTests
            {
                private static void Go() { _ = DirectHelper.ToString(); }
            }
            """;
        const string parameter = """
            namespace Antiphon.Tests.Checkpoints;
            public static class ParameterHelper
            {
                public static void Run(string directory)
                {
                    var psi = new ProcessStartInfo("pwsh") { WorkingDirectory = directory };
                }
            }
            public sealed class ParameterCallerTests
            {
                private static void Go() { ParameterHelper.Run(CheckpointFixtures.RepoRoot); }
            }
            [Category("Unit")]
            public sealed class ParameterOtherTests
            {
                private static void Go() { ParameterHelper.Run(Path.GetTempPath()); }
            }
            """;
        SharedCheckoutSourceCensus.ClassesIn(direct).ShouldBe(
        [
            "Antiphon.Tests.Checkpoints.DirectCallerTests",
            "Antiphon.Tests.Checkpoints.DirectHelper",
        ]);
        SharedCheckoutSourceCensus.ClassesIn(parameter).ShouldBe(["Antiphon.Tests.Checkpoints.ParameterCallerTests"]);
    }

    [Test]
    public void C1816_checkpoints_namespace_outside_the_checkpoints_folder_is_in_the_live_census()
    {
        var directory = Path.Combine(CheckpointFixtures.RepoRoot, "tests", "Antiphon.Tests", "Checkpoints");
        var starters = SharedCheckoutSourceCensus.ClassesStartingInSharedCheckout(directory);
        starters.ShouldContain("Antiphon.Tests.Checkpoints.Sub.C1816OutsideFolderProbe");
        starters.ShouldNotContain("Antiphon.Tests.Scripts.RunCheckpointRepeatScriptTests");
    }

    [Test]
    public void C1810_target_typed_and_nested_process_start_is_the_shared_checkout_use()
    {
        const string source = """
            namespace Antiphon.Tests.Checkpoints
            {
                public sealed class TargetTypedTests
                {
                    private static ProcessStartInfo Arrow() => new("pwsh") { WorkingDirectory = CheckpointFixtures.RepoRoot };
                    private static ProcessStartInfo Block()
                    {
                        return new("pwsh") { WorkingDirectory = CheckpointFixtures.RepoRoot };
                    }
                }
                public sealed class OuterTests
                {
                    public sealed class InnerTests
                    {
                        private static void Run()
                        {
                            var alias = CheckpointFixtures.RepoRoot;
                            var psi = new ProcessStartInfo("dotnet") { WorkingDirectory = alias };
                            _ = psi;
                        }
                    }
                }
            }
            namespace Antiphon.Tests.Checkpoints.Sub
            {
                [Category("Unit")]
                public sealed class HostTests
                {
                    private static void Run()
                    {
                        ProcessStartInfo psi = new("dotnet") { WorkingDirectory = CheckpointFixtures.RepoRoot };
                        _ = psi;
                    }
                }
            }
            """;
        SharedCheckoutSourceCensus.ClassesIn(source).ShouldBe(
        [
            "Antiphon.Tests.Checkpoints.OuterTests+InnerTests",
            "Antiphon.Tests.Checkpoints.Sub.HostTests",
            "Antiphon.Tests.Checkpoints.TargetTypedTests",
        ]);
    }

    [Test]
    public void C1810_nested_unmarked_strict_class_is_named()
    {
        var type = FakeNestedClass(CheckpointsNamespace, "OuterTests", "InnerStrictTests", typeof(ProcessSpawnLimit), marked: false);
        type.IsNested.ShouldBeTrue();
        type.Namespace.ShouldBe(CheckpointsNamespace);
        var misses = CheckpointLimiterMisses([type], out _);
        misses.ShouldContain(
            line => line.Contains(type.FullName!, StringComparison.Ordinal) && line.Contains("[SharedCheckoutChild]", StringComparison.Ordinal),
            string.Join(Environment.NewLine, misses));
        misses.Count.ShouldBe(1, string.Join(Environment.NewLine, misses));
    }

    [Test]
    public void C1810_nested_marked_strict_class_passes()
    {
        var type = FakeNestedClass(CheckpointsNamespace, "OuterTests", "InnerMarkedTests", typeof(ProcessSpawnLimit), marked: true);
        var misses = CheckpointLimiterMisses([type], out var limited);
        limited.ShouldBe(1);
        misses.ShouldBeEmpty(string.Join(Environment.NewLine, misses));
    }

    [Test]
    public void C1810_sub_namespace_unmarked_strict_class_is_named()
    {
        var type = FakeClass(CheckpointsNamespace + ".Sub", "HostStrictTests", typeof(ProcessSpawnLimit), marked: false);
        var misses = CheckpointLimiterMisses([type], out _);
        misses.ShouldContain(
            line => line.Contains(type.FullName!, StringComparison.Ordinal) && line.Contains("[SharedCheckoutChild]", StringComparison.Ordinal),
            string.Join(Environment.NewLine, misses));
        misses.Count.ShouldBe(1, string.Join(Environment.NewLine, misses));
    }

    [Test]
    public void C1810_sub_namespace_marked_strict_class_passes()
    {
        var type = FakeClass(CheckpointsNamespace + ".Sub", "HostMarkedTests", typeof(ProcessSpawnLimit), marked: true);
        var misses = CheckpointLimiterMisses([type], out var limited);
        limited.ShouldBe(1);
        misses.ShouldBeEmpty(string.Join(Environment.NewLine, misses));
    }

    [Test]
    public void C1810_namespace_sharing_only_the_checkpoints_prefix_is_outside()
    {
        var type = FakeClass(CheckpointsNamespace + "Extra", "MarkedStrictTests", typeof(ProcessSpawnLimit), marked: true);
        var misses = CheckpointLimiterMisses([type], out _);
        misses.ShouldContain(
            line => line.Contains(type.FullName!, StringComparison.Ordinal) && line.Contains("[SharedCheckoutChild]", StringComparison.Ordinal),
            string.Join(Environment.NewLine, misses));
    }

    private const string CheckpointsNamespace = "Antiphon.Tests.Checkpoints";

    /// <summary>A public class in its own collectible in-memory assembly, carrying only the given attributes.</summary>
    private static Type FakeClass(string ns, string name, Type? limit, bool marked)
    {
        var module = AssemblyBuilder
            .DefineDynamicAssembly(new AssemblyName("C1807CensusFake" + Guid.NewGuid().ToString("N")), AssemblyBuilderAccess.RunAndCollect)
            .DefineDynamicModule("C1807CensusFake");
        var builder = module.DefineType(ns + "." + name, TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Class);
        ApplyCensusAttributes(builder, limit, marked);
        var type = builder.CreateType();
        HasSpawnLimiter(type, typeof(ProcessSpawnLimit)).ShouldBe(limit == typeof(ProcessSpawnLimit));
        HasSpawnLimiter(type, typeof(CheckpointToolSpawnLimit)).ShouldBe(limit == typeof(CheckpointToolSpawnLimit));
        return type;
    }

    private static Type FakeNestedClass(string outerNamespace, string outerName, string innerName, Type? limit, bool marked)
    {
        var module = AssemblyBuilder
            .DefineDynamicAssembly(new AssemblyName("C1810CensusFake" + Guid.NewGuid().ToString("N")), AssemblyBuilderAccess.RunAndCollect)
            .DefineDynamicModule("C1810CensusFake");
        var outer = module.DefineType(outerNamespace + "." + outerName, TypeAttributes.Public | TypeAttributes.Class);
        var inner = outer.DefineNestedType(innerName, TypeAttributes.NestedPublic | TypeAttributes.Sealed | TypeAttributes.Class);
        ApplyCensusAttributes(inner, limit, marked);
        outer.CreateType();
        var type = inner.CreateType();
        HasSpawnLimiter(type, typeof(ProcessSpawnLimit)).ShouldBe(limit == typeof(ProcessSpawnLimit));
        HasSpawnLimiter(type, typeof(CheckpointToolSpawnLimit)).ShouldBe(limit == typeof(CheckpointToolSpawnLimit));
        return type;
    }

    private static void ApplyCensusAttributes(TypeBuilder builder, Type? limit, bool marked)
    {
        if (limit is not null)
        {
            var limiter = typeof(ParallelLimiterAttribute<>).MakeGenericType(limit).GetConstructor(Type.EmptyTypes)
                .ShouldNotBeNull("ParallelLimiter<T> has a parameterless constructor");
            builder.SetCustomAttribute(new CustomAttributeBuilder(limiter, []));
        }

        if (marked)
            builder.SetCustomAttribute(new CustomAttributeBuilder(typeof(SharedCheckoutChildAttribute).GetConstructor(Type.EmptyTypes)!, []));
    }

    private static bool IsSharedCheckoutChild(Type type) =>
        Attribute.GetCustomAttribute(type, typeof(SharedCheckoutChildAttribute), inherit: false) is not null;

    /// <summary>The Checkpoints classes the census keeps on the strict lane: those carrying [SharedCheckoutChild].</summary>
    private static List<Type> SharedCheckoutCheckpointClasses() =>
        CheckpointCandidateTypes().Where(IsSharedCheckoutChild).ToList();

    /// <summary>
    /// The Checkpoints limiter census over <paramref name="types"/>, from attributes alone; one line per miss.
    /// A limited class in <see cref="CheckpointsNamespace"/>, a sub-namespace, or a nested class of either
    /// carries CheckpointToolSpawnLimit unless it carries [SharedCheckoutChild], which requires ProcessSpawnLimit.
    /// The marker is refused outside that namespace. A class that lost both attributes is caught by the
    /// source walk, not by this attribute pass.
    /// </summary>
    private static List<string> CheckpointLimiterMisses(IEnumerable<Type> types, out int limited)
    {
        const BindingFlags declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance
            | BindingFlags.Static | BindingFlags.DeclaredOnly;
        var misses = new List<string>();
        limited = 0;
        foreach (var type in types)
        {
            var shared = IsSharedCheckoutChild(type);
            if (!IsCheckpointsCensusType(type))
            {
                if (shared)
                    misses.Add(type.FullName + " carries [SharedCheckoutChild] outside " + CheckpointsNamespace
                        + " (including its sub-namespaces and nested classes); remove it, the marker only selects the strict lane there");
                continue;
            }

            var strict = HasSpawnLimiter(type, typeof(ProcessSpawnLimit));
            var tool = HasSpawnLimiter(type, typeof(CheckpointToolSpawnLimit));
            var git = HasSpawnLimiter(type, typeof(CheckpointGitSpawnLimit));
            if (strict || tool || git)
                limited++;
            if (git && (strict || tool))
                misses.Add(type.FullName + " carries [ParallelLimiter<CheckpointGitSpawnLimit>] beside "
                    + (strict ? "ProcessSpawnLimit" : "CheckpointToolSpawnLimit") + "; a class is on one lane");
            if (git && shared)
                misses.Add(type.FullName + " carries [SharedCheckoutChild] and must not be on the checkpoint git lane; keep [ParallelLimiter<ProcessSpawnLimit>]");
            if (shared)
            {
                if (!strict)
                    misses.Add(type.FullName + " carries [SharedCheckoutChild] and must keep [ParallelLimiter<ProcessSpawnLimit>]");
                if (tool)
                    misses.Add(type.FullName + " carries [SharedCheckoutChild] and must not carry [ParallelLimiter<CheckpointToolSpawnLimit>]"
                        + "; remove the marker if its children run in a fixture-owned root");
            }
            else if (strict)
            {
                misses.Add(type.FullName + " carries [ParallelLimiter<ProcessSpawnLimit>] without [SharedCheckoutChild]: add [SharedCheckoutChild]"
                    + " if it starts a child with the shared checkout as its working directory, else use"
                    + " [ParallelLimiter<CheckpointToolSpawnLimit>] instead");
            }

            foreach (var method in type.GetMethods(declared))
            {
                var methodStrict = HasSpawnLimiter(method, typeof(ProcessSpawnLimit));
                var methodTool = HasSpawnLimiter(method, typeof(CheckpointToolSpawnLimit));
                if (HasSpawnLimiter(method, typeof(CheckpointGitSpawnLimit)) && (git || methodStrict || methodTool || strict || tool || shared))
                    misses.Add(type.FullName + "." + method.Name + " carries [ParallelLimiter<CheckpointGitSpawnLimit>] with another lane"
                        + " or on a git-lane or [SharedCheckoutChild] class; a method takes the git lane only alone on an otherwise unlimited class");
                if (!methodStrict && !methodTool)
                    continue;
                limited++;
                if (shared)
                {
                    if (!methodStrict || methodTool)
                        misses.Add(type.FullName + "." + method.Name + " is in a [SharedCheckoutChild] class and must keep only [ParallelLimiter<ProcessSpawnLimit>]");
                }
                else if (!methodTool || methodStrict)
                {
                    misses.Add(type.FullName + "." + method.Name + " must carry only [ParallelLimiter<CheckpointToolSpawnLimit>]");
                }
            }
        }

        return misses;
    }

    [Test]
    public void Process_spawn_guard_still_covers_classes_outside_the_checkpoint_tool_lane()
    {
        foreach (var type in StrictClasses.Concat(SharedCheckoutCheckpointClasses()))
        {
            HasSpawnLimiter(type, typeof(ProcessSpawnLimit))
                .ShouldBeTrue($"{type.Name} must carry [ParallelLimiter<ProcessSpawnLimit>]");
            HasSpawnLimiter(type, typeof(CheckpointToolSpawnLimit))
                .ShouldBeFalse($"{type.Name} is outside the checkpoint-tool lane");
        }

        StrictClasses.Where(IsCheckpointsCensusType).Select(type => type.Name).ShouldBeEmpty(
            "a Checkpoints class joins the strict lane through [SharedCheckoutChild], not a roster entry");
    }

    [Test]
    public void No_class_carries_both_limiters()
    {
        StrictClasses.Intersect(GitOnlyClasses).ShouldBeEmpty("a class belongs to one roster");
        StrictClasses.Intersect(ScriptModelClasses).ShouldBeEmpty("a class belongs to one roster");
        GitOnlyClasses.Intersect(ScriptModelClasses).ShouldBeEmpty("a class belongs to one roster");
        StrictClasses.ShouldContain(typeof(Antiphon.Tests.Scripts.BuildSlotScriptTests));
        var seen = new HashSet<Type>();
        var both = new List<string>();
        foreach (var type in StrictClasses.Concat(GitOnlyClasses).Concat(ScriptModelClasses).Concat(CheckpointCandidateTypes()))
        {
            if (!seen.Add(type))
                continue;
            var lanes = ClassLanes(type);
            if (lanes.Count > 1)
                both.Add(type.FullName + " carries " + string.Join(" and ", lanes));
            if (!ScriptModelClasses.Contains(type))
                continue;
            var scriptMethods = 0;
            foreach (var method in type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly))
            {
                if (method.GetCustomAttribute<TestAttribute>() is null)
                    continue;
                var methodLanes = MethodLanes(method);
                if (methodLanes.Count > 1)
                    both.Add(type.FullName + "." + method.Name + " carries " + string.Join(" and ", methodLanes));
                else if (methodLanes.Contains("ScriptModelSpawnLimit"))
                    scriptMethods++;
                else if (lanes.Count > 0 && methodLanes.Count == 1 && methodLanes[0] != lanes[0])
                    both.Add(type.FullName + "." + method.Name + " carries " + methodLanes[0] + " on a " + lanes[0] + " class");
            }

            if (scriptMethods == 0)
                both.Add(type.Name + " is on the script-model floor but no test method carries ScriptModelSpawnLimit");
        }

        both.ShouldBeEmpty(string.Join(Environment.NewLine, both));
    }

    private static List<string> ClassLanes(Type type)
    {
        var lanes = new List<string>();
        if (HasSpawnLimiter(type, typeof(ProcessSpawnLimit))) lanes.Add(nameof(ProcessSpawnLimit));
        if (HasSpawnLimiter(type, typeof(GitProcessSpawnLimit))) lanes.Add(nameof(GitProcessSpawnLimit));
        if (HasSpawnLimiter(type, typeof(CheckpointToolSpawnLimit))) lanes.Add(nameof(CheckpointToolSpawnLimit));
        if (HasSpawnLimiter(type, typeof(CheckpointGitSpawnLimit))) lanes.Add(nameof(CheckpointGitSpawnLimit));
        if (HasSpawnLimiter(type, typeof(ScriptModelSpawnLimit))) lanes.Add(nameof(ScriptModelSpawnLimit));
        if (HasSpawnLimiter(type, typeof(RepositoryReaderSpawnLimit))) lanes.Add(nameof(RepositoryReaderSpawnLimit));
        return lanes;
    }

    private static List<string> MethodLanes(MethodInfo method)
    {
        var lanes = new List<string>();
        if (HasSpawnLimiter(method, typeof(ProcessSpawnLimit))) lanes.Add(nameof(ProcessSpawnLimit));
        if (HasSpawnLimiter(method, typeof(GitProcessSpawnLimit))) lanes.Add(nameof(GitProcessSpawnLimit));
        if (HasSpawnLimiter(method, typeof(CheckpointToolSpawnLimit))) lanes.Add(nameof(CheckpointToolSpawnLimit));
        if (HasSpawnLimiter(method, typeof(CheckpointGitSpawnLimit))) lanes.Add(nameof(CheckpointGitSpawnLimit));
        if (HasSpawnLimiter(method, typeof(ScriptModelSpawnLimit))) lanes.Add(nameof(ScriptModelSpawnLimit));
        if (HasSpawnLimiter(method, typeof(RepositoryReaderSpawnLimit))) lanes.Add(nameof(RepositoryReaderSpawnLimit));
        return lanes;
    }

    private static bool HasSpawnLimiter(MemberInfo member, Type limit) =>
        Attribute.IsDefined(member, typeof(ParallelLimiterAttribute<>).MakeGenericType(
            member.Module.Assembly.GetType(limit.FullName!) ?? limit));

    private static bool IsCheckpointsCensusType(Type type)
    {
        var ns = type.Namespace;
        return ns == CheckpointsNamespace
            || (ns is not null && ns.StartsWith(CheckpointsNamespace + ".", StringComparison.Ordinal));
    }

    private static readonly string[] CheckpointSourceDirectories =
    [
        Path.Combine(CheckpointFixtures.RepoRoot, "tests", "Antiphon.Tests", "Checkpoints"),
        Path.Combine(CheckpointFixtures.RepoRoot, "tests", "Antiphon.Tests.Checkpoints.Contracts", "Checkpoints"),
    ];

    private static IEnumerable<Type> CheckpointCandidateTypes()
    {
        foreach (var type in CheckpointCensusAssembly.All.SelectMany(LoadableTypes))
        {
            if (!IsCheckpointsCensusType(type))
                continue;
            yield return type;
        }
    }

    // CARD-1421 repair (Review b529639c D-1): ScriptHarnessProcess starts a pwsh (or C# harness) root, so a class that
    // reaches it is not git-only. DirectoryLink and DirectoryLinkCommand were listed while the Windows junction ran
    // Scripts/Fixtures/directory-link.ps1 through it; since unit 35 of the 2026-11-22 plan DirectoryLink makes the junction
    // in process and DirectoryLinkCommand is gone. The scan reflects over the compiled type: partial-class siblings, async
    // state machines, lambdas and local functions all compile into the class or its nested types, so none of them can
    // hide a reference.
    private static readonly Type[] PwshBackedHelpers =
    [
        typeof(ScriptHarnessProcess),
    ];

    [Test]
    public void Git_lane_classes_do_not_reach_the_pwsh_backed_link_helpers()
    {
        var gitLane = LoadableTypes(typeof(ProcessSpawnLimitTests).Assembly)
            .Where(type => !type.IsNested
                && Attribute.GetCustomAttribute(type, typeof(ParallelLimiterAttribute<GitProcessSpawnLimit>)) is not null)
            .OrderBy(type => type.FullName, StringComparer.Ordinal)
            .ToList();
        gitLane.Count.ShouldBeGreaterThanOrEqualTo(GitOnlyClasses.Length, "the git roster is a floor of the git lane");

        var offenders = gitLane
            .SelectMany(type => HelperReferences(type).Select(reference => $"{type.Name}: {reference}"))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(line => line, StringComparer.Ordinal)
            .ToList();
        offenders.ShouldBeEmpty(
            "a git-lane class reaches a pwsh-backed helper and belongs on [ParallelLimiter<ProcessSpawnLimit>]:"
            + Environment.NewLine + string.Join(Environment.NewLine, offenders));
    }

    private static IEnumerable<Type> LoadableTypes(Assembly assembly)
    {
        try { return assembly.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { return ex.Types.Where(type => type is not null).Select(type => type!); }
    }

    /// <summary>Every pwsh-backed helper the type, its nested types, their signatures, locals and IL reach.</summary>
    private static IEnumerable<string> HelperReferences(Type root)
    {
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance
            | BindingFlags.Static | BindingFlags.DeclaredOnly;
        var pending = new Stack<Type>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var type = pending.Pop();
            foreach (var nested in type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
                pending.Push(nested);
            foreach (var field in type.GetFields(all))
                if (ReachesHelper(field.FieldType, out var hit))
                    yield return $"field {field.Name} is {hit}";
            foreach (var method in type.GetMethods(all).Cast<MethodBase>().Concat(type.GetConstructors(all)))
            {
                if (method is MethodInfo info && ReachesHelper(info.ReturnType, out var returned))
                    yield return $"{method.Name} returns {returned}";
                foreach (var parameter in method.GetParameters())
                    if (ReachesHelper(parameter.ParameterType, out var accepted))
                        yield return $"{method.Name}({parameter.Name}) is {accepted}";
                var body = method.GetMethodBody();
                if (body is null)
                    continue;
                foreach (var local in body.LocalVariables)
                    if (ReachesHelper(local.LocalType, out var held))
                        yield return $"{method.Name} holds a {held}";
                foreach (var member in ReferencedMembers(method, body))
                {
                    if (member is Type referencedType)
                    {
                        if (ReachesHelper(referencedType, out var named))
                            yield return $"{method.Name} names {named}";
                    }
                    else if (member.DeclaringType is { } owner && ReachesHelper(owner, out var called))
                        yield return $"{method.Name} calls {called}.{member.Name}";
                }
            }
        }
    }

    private static bool ReachesHelper(Type type, out string hit)
    {
        hit = "";
        var current = type;
        while (current.HasElementType)
            current = current.GetElementType()!;
        if (current.IsGenericParameter)
            return false;
        if (current.IsConstructedGenericType)
        {
            foreach (var argument in current.GetGenericArguments())
                if (ReachesHelper(argument, out hit))
                    return true;
            current = current.GetGenericTypeDefinition();
        }
        for (var outer = current; outer is not null; outer = outer.DeclaringType)
        {
            if (PwshBackedHelpers.Contains(outer))
            {
                hit = outer.Name;
                return true;
            }
        }
        return false;
    }

    private static readonly Dictionary<short, OpCode> OpCodeByValue = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Where(field => field.FieldType == typeof(OpCode))
        .Select(field => (OpCode)field.GetValue(null)!)
        .ToDictionary(opCode => opCode.Value);

    /// <summary>The methods, fields and types a body's IL names through metadata tokens.</summary>
    internal static IEnumerable<MemberInfo> ReferencedMembers(MethodBase method, MethodBody body)
    {
        var il = body.GetILAsByteArray();
        if (il is null)
            yield break;
        var typeArguments = method.DeclaringType is { IsGenericType: true } declaring ? declaring.GetGenericArguments() : null;
        var methodArguments = method.IsGenericMethod ? method.GetGenericArguments() : null;
        var offset = 0;
        while (offset < il.Length)
        {
            short value = il[offset++];
            if (value == 0xFE)
                value = unchecked((short)(0xFE00 | il[offset++]));
            if (!OpCodeByValue.TryGetValue(value, out var opCode))
                throw new InvalidOperationException($"{method.DeclaringType?.Name}.{method.Name}: unknown IL opcode 0x{value:X4} at {offset - 1}");
            var operandSize = opCode.OperandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(il, offset),
                _ => 4,
            };
            if (opCode.OperandType is OperandType.InlineMethod or OperandType.InlineField or OperandType.InlineType or OperandType.InlineTok)
            {
                MemberInfo? member = null;
                try { member = method.Module.ResolveMember(BitConverter.ToInt32(il, offset), typeArguments, methodArguments); }
                catch (ArgumentException) { }
                if (member is not null)
                    yield return member;
            }
            offset += operandSize;
        }
    }

    [Test]
    public void Live_runner_send_input_method_carries_the_limiter()
    {
        var method = typeof(AgentSessionRuntimeTests).GetMethod(
            nameof(AgentSessionRuntimeTests.Backend_runtime_can_send_input_to_live_runner_session_after_restart),
            BindingFlags.Instance | BindingFlags.Public);
        method.ShouldNotBeNull();
        Attribute.GetCustomAttribute(method, typeof(ParallelLimiterAttribute<ProcessSpawnLimit>))
            .ShouldNotBeNull("the one method that starts a pty-host must carry the limiter; the rest of the class is fakes");
    }
}
