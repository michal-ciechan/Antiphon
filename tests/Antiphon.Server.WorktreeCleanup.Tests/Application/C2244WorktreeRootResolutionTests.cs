using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Git;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2244: a relative <c>Git:WorktreeBasePath</c> resolved under the application base directory for worktree
/// creation but under the process working directory for cleanup, retirement, desktop legacy release, evidence
/// retention and lock diagnostics. Every site now resolves through <see cref="WorktreeRoots"/>; an absolute value
/// resolves byte-for-byte as before. The application base is scoped per test so it differs from the working directory.
/// </summary>
[Category("Unit")]
public sealed class C2244WorktreeRootResolutionTests
{
    private const string Relative = "c2244-managed-trees";
    private static readonly string AppBase = Path.Combine(Path.GetTempPath(), "c2244-app-base-" + Guid.NewGuid().ToString("N"));

    [Test]
    [Arguments("create")] [Arguments("cleanup")] [Arguments("retirement")] [Arguments("desktop-legacy")] [Arguments("evidence-retention")]
    public void Relative_base_path_resolves_under_the_application_base(string site)
    {
        using var scope = WorktreeRoots.UseBaseDirectoryForTests(AppBase);
        var expected = Path.GetFullPath(Path.Combine(AppBase, Relative));
        Path.GetFullPath(Relative).ShouldNotBe(expected, "precondition: the working directory differs from the application base");

        var resolved = ResolveAt(site, new GitSettings { WorktreeBasePath = Relative });

        resolved.ShouldBe(site == "evidence-retention" ? Path.Combine(expected, ".retained") : expected, site);
    }

    [Test]
    [Arguments("create", false)] [Arguments("cleanup", false)] [Arguments("retirement", false)]
    [Arguments("desktop-legacy", false)] [Arguments("evidence-retention", false)]
    [Arguments("create", true)] [Arguments("cleanup", true)] [Arguments("retirement", true)]
    [Arguments("desktop-legacy", true)] [Arguments("evidence-retention", true)]
    public void Absolute_base_path_resolves_exactly_as_before(string site, bool trailingSeparator)
    {
        using var scope = WorktreeRoots.UseBaseDirectoryForTests(AppBase);
        var absolute = Path.Combine(Path.GetTempPath(), "c2244-absolute", "trees") + (trailingSeparator ? Path.DirectorySeparatorChar : "");

        var resolved = ResolveAt(site, new GitSettings { WorktreeBasePath = absolute });

        // The formulas each site used before CARD-2244, literally.
        var before = site switch
        {
            "desktop-legacy" => Path.TrimEndingDirectorySeparator(Path.GetFullPath(absolute)),
            "evidence-retention" => Path.Combine(absolute, ".retained"),
            _ => Path.GetFullPath(absolute),
        };
        resolved.ShouldBe(before, site);
        resolved.ShouldNotContain(AppBase);
    }

    [Test]
    public async Task Lock_diagnostics_guard_the_relative_managed_root_under_the_application_base()
    {
        using var scope = WorktreeRoots.UseBaseDirectoryForTests(AppBase);
        var managed = Path.GetFullPath(Path.Combine(AppBase, Relative));

        var snapshot = await CaptureAsync(Relative, scratch: Path.Combine(managed, "scratch"));

        snapshot.Reason.ShouldBe("ExternalControlRootRequired");
    }

    [Test]
    [Arguments(true)] [Arguments(false)]
    public async Task Lock_diagnostics_guard_an_absolute_managed_root_as_before(bool scratchInside)
    {
        using var scope = WorktreeRoots.UseBaseDirectoryForTests(AppBase);
        var absolute = Path.Combine(Path.GetTempPath(), "c2244-absolute", "trees");

        var snapshot = await CaptureAsync(absolute,
            scratch: scratchInside ? Path.Combine(absolute, "scratch") : Path.Combine(Path.GetTempPath(), "c2244-outside-scratch"));

        // Outside the managed root the capture proceeds to the tool, which this fixture fails deliberately.
        snapshot.Reason.ShouldBe(scratchInside ? "ExternalControlRootRequired" : "DiagnosticFailed");
    }

    private static string ResolveAt(string site, GitSettings git) => site switch
    {
        "create" => WorktreeRoots.Resolve(git),
        "cleanup" => new CardWorktreeCleanupExecutor(null!, null!, null!, null!, null!, null!, null!, null!,
            TimeProvider.System, null!, Options.Create(git), null!).ManagedRoot(),
        "retirement" => Retirement(git).ResolveManagedRoot(),
        "desktop-legacy" => new DesktopLegacyReleasePolicyService(null!, null!, Retirement(git), null!, null!, null!, null!,
            Options.Create(git), TimeProvider.System, NullLogger<DesktopLegacyReleasePolicyService>.Instance).ResolveRoot(),
        "evidence-retention" => new FileSystemEvidenceRetention(Options.Create(new WorktreeCleanupSettings()), Options.Create(git),
            NullLogger<FileSystemEvidenceRetention>.Instance).Root,
        _ => throw new ArgumentOutOfRangeException(nameof(site), site, null),
    };

    private static TaskWorktreeRetirementService Retirement(GitSettings git) => new(null!, null!, null!, null!,
        TimeProvider.System, Options.Create(new WorktreeResidueSettings()), Options.Create(git),
        NullLogger<TaskWorktreeRetirementService>.Instance);

    private static Task<WorktreeLockSnapshot> CaptureAsync(string basePath, string scratch) =>
        new WindowsWorktreeLockDiagnostics(new StopAtToolIO(scratch),
            Options.Create(new WorktreeLockSettings { HandleExecutablePath = Path.Combine(Path.GetTempPath(), "c2244-handle.exe") }),
            Options.Create(new GitSettings { WorktreeBasePath = basePath }), TimeProvider.System)
            .CaptureAsync(Path.Combine(Path.GetTempPath(), "c2244-target-tree"), CancellationToken.None);

    /// <summary>Passes every precondition, then fails the tool identity read so nothing is launched.</summary>
    private sealed class StopAtToolIO(string scratch) : WorktreeDiagnosticIO(new WorktreeNativeIO())
    {
        public override bool Supported => true;
        public override bool Elevated => true;
        public override bool LicenseReady => true;
        public override string ScratchRoot => scratch;
        public override bool Exists(string path) => true;
        public override bool TrustedExecutable(string path) => true;
        public override (string Version, string Identity) ToolIdentity(string path) => throw new IOException("c2244 fixture stops at the tool");
    }
}
