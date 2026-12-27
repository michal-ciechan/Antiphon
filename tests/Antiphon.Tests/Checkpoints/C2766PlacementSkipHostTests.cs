using Antiphon.Checkpoints;
using Antiphon.Tests.Application;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

/// <summary>
/// CARD-2766: a receipt may list the skips that host cannot run. WindowsOnly stays the strict array, so a comment,
/// a duplicate, or a split entry refuses the roster on either host. A Windows receipt reads Native, NativeSourceOnly,
/// Existing and LinuxOnly, including a const reason and the helper flag, and still refuses a WindowsOnly skip.
/// </summary>
[Category("Unit")]
public sealed class C2766PlacementSkipHostTests : CheckpointTestBase
{
    private const string WindowsOnlyCase = "Antiphon.Tests.Scripts.C2766Fixture.Windows_only_case";
    private const string LinuxOnlyCase = "Antiphon.Tests.Scripts.C2766Fixture.Linux_only_case";
    private const string NativeCase = "Antiphon.Tests.Scripts.C2766Fixture.Native_case";
    private const string SourceCase = "Antiphon.Tests.Scripts.C2766Fixture.Source_case";
    private const string ExistingCase = "Antiphon.Tests.Scripts.C2766Fixture.Existing_case";
    private const string PortableCase = "Antiphon.Tests.Scripts.C2766Fixture.Portable_case";

    [Test]
    [Timeout(60_000)]
    public void Non_windows_host_admits_only_windows_only_skips()
    {
        var committed = Commit(FixtureRoster());
        Qualify(committed, "Linux 6.8.0", WindowsOnlyCase).ShouldBeNull();
        Qualify(committed, "Darwin 24.6.0", WindowsOnlyCase).ShouldBeNull();
        Qualify(committed, "Linux 6.8.0", LinuxOnlyCase).ShouldBe("skip_identity_unlisted");
        Qualify(committed, "Linux 6.8.0", NativeCase).ShouldBe("skip_identity_unlisted");
        Qualify(committed, "Debian GNU/Linux 12 (bookworm)", PortableCase).ShouldBe("skip_identity_unlisted");
    }

    [Test]
    [Timeout(60_000)]
    public void Windows_host_admits_linux_only_and_gate_skips()
    {
        var committed = Commit(FixtureRoster());
        Qualify(committed, "Microsoft Windows 10.0.26100", LinuxOnlyCase).ShouldBeNull();
        Qualify(committed, "Microsoft Windows 10.0.26100", NativeCase).ShouldBeNull();
        Qualify(committed, "Microsoft Windows 10.0.26100", SourceCase).ShouldBeNull();
        Qualify(committed, "Microsoft Windows 10.0.26100", ExistingCase).ShouldBeNull();
        Qualify(committed, "Microsoft Windows 10.0.26100", WindowsOnlyCase).ShouldBe("skip_identity_unlisted");
        Qualify(committed, "Microsoft Windows 10.0.26100", PortableCase).ShouldBe("skip_identity_unlisted");

        var historical = Commit(FixtureRoster(linuxOnly: false));
        Qualify(historical, "Windows 11", NativeCase).ShouldBeNull();
        Qualify(historical, "Windows 11", LinuxOnlyCase).ShouldBe("skip_identity_unlisted");
    }

    [Test]
    [Timeout(60_000)]
    public void Unknown_host_stays_ineligible()
    {
        var committed = Commit(FixtureRoster());
        Qualify(committed, "unexpected", WindowsOnlyCase).ShouldBe("skip_host_ineligible");
        Qualify(committed, "", LinuxOnlyCase).ShouldBe("skip_host_ineligible");
        Qualify(committed, "linux", WindowsOnlyCase).ShouldBe("skip_host_ineligible");
    }

    [Test]
    [Timeout(60_000)]
    public void Corrupt_windows_only_invalidates_either_host()
    {
        var comment = Commit(FixtureRoster(windowsOnlyBody: """
                    // a comment is not an entry
                    new("Antiphon.Tests.Scripts", "C2766Fixture", "Windows_only_case", 1, "windows"),
            """));
        Qualify(comment, "Microsoft Windows 10.0.26100", LinuxOnlyCase).ShouldBe("skip_roster_invalid");
        Qualify(comment, "Linux 6.8.0", WindowsOnlyCase).ShouldBe("skip_roster_invalid");

        var duplicate = Commit(FixtureRoster(windowsOnlyBody: """
                    new("Antiphon.Tests.Scripts", "C2766Fixture", "Windows_only_case", 1, "windows"),
                    new("Antiphon.Tests.Scripts", "C2766Fixture", "Windows_only_case", 1, "windows"),
            """));
        Qualify(duplicate, "Microsoft Windows 10.0.26100", LinuxOnlyCase).ShouldBe("skip_roster_invalid");

        var split = Commit(FixtureRoster(windowsOnlyBody: """
                    new(
                        "Antiphon.Tests.Scripts", "C2766Fixture", "Windows_only_case", 1, "windows"),
            """));
        Qualify(split, "Linux 6.8.0", WindowsOnlyCase).ShouldBe("skip_roster_invalid");

        var crossed = Commit(FixtureRoster(linuxOnlyBody: """
                    new("Antiphon.Tests.Scripts", "C2766Fixture", "Native_case", 1, "same identity on two admitted arrays"),
            """));
        Qualify(crossed, "Microsoft Windows 10.0.26100", NativeCase).ShouldBe("skip_roster_invalid");
    }

    [Test]
    [Timeout(60_000)]
    public void Real_roster_admits_helper_and_linux_only_rows_on_windows()
    {
        var roster = File.ReadAllText(Path.Combine(DelegateScriptRunner.RepoRoot, "tests", "Antiphon.Tests", "Scripts", "WindowsUnitSkipRoster.cs"));
        var committed = Commit(roster);
        Qualify(committed, "Microsoft Windows 10.0.26100",
            "Antiphon.Tests.Scripts.RemoteScriptContractTests.C1105_Git_audit_recovery_tips").ShouldBeNull();
        Qualify(committed, "Microsoft Windows 10.0.26100",
            "Antiphon.Tests.Scripts.RemoteScriptContractTests.C1335_Mirror_owner_stamp_in_linked_admin").ShouldBeNull();
        Qualify(committed, "Microsoft Windows 10.0.26100",
            "Antiphon.Tests.Scripts.VolumeRetirementContentTests.Test_output_preserves_local_work_and_routes_origins").ShouldBeNull();
        Qualify(committed, "Microsoft Windows 10.0.26100",
            "Antiphon.Agents.Pty.Tests.Card0490NativeCustodyTests.Abrupt_Qemu_stop_joins_and_rejects_partial_evidence").ShouldBeNull();
        const string windowsOnly = "Antiphon.Tests.Scripts.WindowsUnitPlatformAdmissionTests.C1210_Windows_linux_only_outcomes_are_exact";
        Qualify(committed, "Microsoft Windows 10.0.26100", windowsOnly).ShouldBe("skip_identity_unlisted");
        Qualify(committed, "Debian GNU/Linux 12 (bookworm)", windowsOnly).ShouldBeNull();
        Qualify(committed, "Debian GNU/Linux 12 (bookworm)",
            "Antiphon.Agents.Pty.Tests.Card0490NativeCustodyTests.Abrupt_Qemu_stop_joins_and_rejects_partial_evidence")
            .ShouldBe("skip_identity_unlisted");
    }

    private (InMemoryCheckpointGit Git, string Repo, string Sha) Commit(string roster)
    {
        var repo = TempDir();
        var path = Path.Combine(repo, "tests", "Antiphon.Tests", "Scripts", "WindowsUnitSkipRoster.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, roster);
        var git = new InMemoryCheckpointGit(repo);
        git.AddAll();
        return (git, repo, git.Commit());
    }

    private string? Qualify((InMemoryCheckpointGit Git, string Repo, string Sha) committed, string os, string identity)
    {
        var split = identity.LastIndexOf('.');
        var trx = Path.Combine(TempDir(), Guid.NewGuid().ToString("N") + ".trx");
        File.WriteAllText(trx, Trx(identity[..split], identity[(split + 1)..]));
        return ReceiptQualification.PlacementSkips(
            new ReportModel { Host = new ReportHost { Os = os } },
            new ReportRow { Id = "CP-1", Trx = trx, Executed = 0, Passed = 0, Failed = 0, Skipped = 1 },
            committed.Sha, 1, committed.Repo, git: committed.Git);
    }

    private static string FixtureRoster(string? windowsOnlyBody = null, string? linuxOnlyBody = null, bool linuxOnly = true)
    {
        windowsOnlyBody ??= """
                    new("Antiphon.Tests.Scripts", "C2766Fixture", "Windows_only_case", 1, "windows"),
            """;
        linuxOnlyBody ??= """
                    new("Antiphon.Tests.Scripts", "C2766Fixture", "Linux_only_case", 1, "linux"),
            """;
        var linuxArray = linuxOnly
            ? $$"""
                internal static readonly Entry[] LinuxOnly =
                [
            {{linuxOnlyBody}}
                ];
            """
            : "";
        return $$"""
            internal static class WindowsUnitSkipRoster
            {
                internal static readonly Entry[] Portable =
                [
                    new("Antiphon.Tests.Scripts", "C2766Fixture", "Portable_case", 1, "not a host skip"),
                ];
                internal static readonly Entry[] Native =
                [
                    new("Antiphon.Tests.Scripts", "C2766Fixture", "Native_case", 1, "native"),
                ];
                internal static readonly Entry[] NativeSourceOnly =
                [
                    new(
                        "Antiphon.Tests.Scripts",
                        "C2766Fixture",
                        "Source_case",
                        1,
                        SourceReason,
                        Helper: true),
                ];
                internal static readonly Entry[] Existing =
                [
                    new("Antiphon.Tests.Scripts", "C2766Fixture", "Existing_case", 1, SourceReason, true),
                ];
                internal static readonly Entry[] WindowsOnly =
                [
            {{windowsOnlyBody}}
                ];
            {{linuxArray}}
            }
            """;
    }

    private static string Trx(string className, string method) => $"""
        <?xml version="1.0" encoding="utf-8"?>
        <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
          <TestDefinitions>
            <UnitTest id="a"><TestMethod className="{className}" name="{method}" /></UnitTest>
          </TestDefinitions>
          <Results>
            <UnitTestResult testId="a" outcome="NotExecuted" />
          </Results>
          <ResultSummary>
            <Counters total="1" executed="0" passed="0" failed="0" notExecuted="1" />
          </ResultSummary>
        </TestRun>
        """;
}
