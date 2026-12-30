using System.Diagnostics;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
[Category("Slow")]
public sealed class AgentTaskLandVerifierTests
{
    [Test]
    [Arguments(0)]
    [Arguments(23)]
    [Timeout(30_000)]
    public async Task Already_exited_build_child_keeps_its_result_and_releases_the_fence(int exitCode, CancellationToken ct)
    {
        using var repo = new ScratchGitRepo("c2858-verifier");
        var verifier = new LandingVerifier
        {
            RunProcess = (cwd, observer, token, _, _) => AgentTaskLandService.RunProcessAsync(cwd, observer,
                token, start =>
                {
                    var child = Process.Start(start).ShouldNotBeNull();
                    // Delay the observer until the exact child has gone. On Linux its /proc
                    // start identity is already gone when the observer gets this handle.
                    if (child.WaitForExit(TimeSpan.FromSeconds(10))) return child;
                    child.Kill(entireProcessTree: true);
                    child.WaitForExit();
                    child.Dispose();
                    throw new TimeoutException("The fixture build child did not exit.");
                }, OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh",
                OperatingSystem.IsWindows() ? ["/d", "/c", $"exit {exitCode}"] : ["-c", $"exit {exitCode}"]),
        };

        await WithOwnedOutputAsync(async output =>
        {
            var result = await verifier.VerifyAsync(repo.Path, null, output, ct);
            result.Passed.ShouldBe(exitCode == 0);
            if (exitCode != 0) result.FailureStep.ShouldBe("build");
            await using var next = await new RepositoryMutationLease(RepositoryGit()).TryAcquireAsync(repo.Path, ct);
            next.ShouldNotBeNull("the completed build and drained streams must not fence the next landing");
        });
    }

    [Test]
    public async Task C448_V35_RealVerifierPreservesPreExistingOutput()
    {
        using var fixture = new ScratchGitRepo("antiphon-land-canceled-verifier");
        var privateFile = Path.Combine(fixture.Path, "bin-land", "keep.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(privateFile)!);
        await File.WriteAllTextAsync(privateFile, "private bytes before canceled verification");
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        Exception? failure = null;
        await WithOwnedOutputAsync(async output =>
        {
            try { await new Antiphon.Server.Infrastructure.Git.LandingVerifier().VerifyAsync(fixture.Path, "fixture-required", output, canceled.Token); }
            catch (Exception ex) { failure = ex; }
        });
        File.Exists(privateFile).ShouldBeTrue("canceled verification cannot make pre-existing output disposable");
        File.ReadAllText(privateFile).ShouldBe("private bytes before canceled verification");
        failure.ShouldBeAssignableTo<OperationCanceledException>();
    }

    [Test]
    [Arguments("pass")]
    [Arguments("fail")]
    [Arguments("cancel")]
    [Arguments("throw")]
    public async Task C448_V32_VerifierOutcomeNeverMakesPrivateOutputDisposable(string outcome)
    {
        await using var h = new LandingSafetyHarness();
        await h.InitializeAsync();
        var source = await h.AddSourceAsync();
        await using (var db = h.CreateContext())
        {
            (await db.AgentTasks.SingleAsync(t => t.Id == h.Fixture.TaskId)).LandVerifyFilter = "fixture-required";
            await db.SaveChangesAsync();
        }
        // Guarded cleanup protects user-local files even inside disposable build output.
        var privateFile = Path.Combine(h.Fixture.Source, "bin-land", "keep.local.json");
        Directory.CreateDirectory(Path.GetDirectoryName(privateFile)!);
        await File.WriteAllTextAsync(privateFile, "pre-existing private verifier bytes");
        using var canceled = new CancellationTokenSource();
        h.Verifier.Passed = outcome != "fail";
        if (outcome == "cancel") h.Verifier.Barrier = () =>
        { canceled.Cancel(); return Task.FromCanceled(canceled.Token); };
        if (outcome == "throw") h.Verifier.Barrier = () => Task.FromException(new VerifierFixtureFailure());
        Exception? failure = null;
        h.Fixture.Git.Trace.Clear();
        try { await h.RunAsync(canceled.Token); }
        catch (Exception ex) { failure = ex; }
        h.Verifier.Calls.ShouldBe(1);
        File.ReadAllText(privateFile).ShouldBe("pre-existing private verifier bytes");
        h.Fixture.Git.Trace.ShouldNotContain(a => a.Contains("remove") || a.Contains("-d"));
        var op = (await h.OperationAsync()).ShouldNotBeNull();
        if (outcome == "pass")
        {
            failure.ShouldBeNull();
            op.Publication.ShouldBe(LandPublicationOutcome.Landed);
            op.Cleanup.ShouldBe(LandCleanupStatus.Refused);
        }
        else
        {
            op.RemoteConfirmedAt.ShouldBeNull();
            op.VerifiedAt.ShouldBeNull();
            h.Fixture.Git.Trace.ShouldNotContain(a => a.Contains("--ff-only") || a[0] == "push");
            (await h.Fixture.RequiredAsync(h.Fixture.Repository, "rev-parse", h.Fixture.TargetRef)).Trim().ShouldBe(h.Fixture.SeedSha);
            if (outcome == "cancel") failure.ShouldBeOfType<TaskCanceledException>();
            else if (outcome == "throw") failure.ShouldBeOfType<VerifierFixtureFailure>();
            else { failure.ShouldBeNull(); op.LastReason.ShouldBe("verification_failed"); }
        }
        (await h.Fixture.RequiredAsync(h.Fixture.Repository, "rev-parse", h.Fixture.SourceRef)).Trim().ShouldBe(source);
        await h.Fixture.AssertRemoteSourceAsync();
    }

    private sealed class VerifierFixtureFailure : Exception;

    // Without a path the verifier builds into a new antiphon-land-verify-<guid> folder under the temp root and keeps it: about
    // 93 MB for a real build. A verification has one output, so a run that wrote the owned folder left no other. It lies
    // outside the fixture checkout, as in production.
    private static async Task WithOwnedOutputAsync(Func<Antiphon.Server.Application.Interfaces.LandingVerificationCorrelation, Task> verify)
    {
        var root = OwnedTempRoot.CreateOwned();
        try
        {
            var artifacts = Path.Combine(root, "artifacts");
            await verify(new(Guid.NewGuid(), Guid.NewGuid(), null, ArtifactsPath: artifacts));
            Directory.Exists(artifacts).ShouldBeTrue("the verifier used the output this test owns");
        }
        finally
        {
            OwnedTempRoot.Release(root);
        }
    }

    // The cases differ only in the filter, so they share one checkout and one output: the first to run builds it, the others
    // run the verifier's build again over it, warm, as the next land does. They run one at a time, in any order.
    [Test]
    [NotInParallel("C448_V34")]
    [Arguments("SelectedPass", true)]
    [Arguments("SelectedFailure", false)]
    [Arguments("DoesNotExist", false)]
    public async Task C448_V34_RealTUnitSelectionRequiresExecutedPassingTests(string method, bool expected)
    {
        var fixture = RealVerifier.Value;
        await fixture.BeginCaseAsync();
        var earlierResults = fixture.ResultsDirectories();

        var result = await new Antiphon.Server.Infrastructure.Git.LandingVerifier().VerifyAsync(fixture.Path,
            $"/*/*/VerificationProbe/{method}", new(Guid.NewGuid(), Guid.NewGuid(), null, ArtifactsPath: fixture.Artifacts),
            CancellationToken.None);

        result.Passed.ShouldBe(expected, result.Description);
        fixture.ResultsDirectories().Except(earlierResults).ShouldHaveSingleItem("each run reports into a new folder, never an earlier case's");
        fixture.AssertBuiltOnce();
        var common = await RepositoryGit().CommonDirectoryAsync(fixture.Path, CancellationToken.None);
        Directory.EnumerateFiles(Path.Combine(common, "antiphon", "children")).ShouldBeEmpty("both real verifier children must be acknowledged exited");
        File.Exists(fixture.Marker).ShouldBe(expected);
        if (expected) result.Description.ShouldContain("tests 1/1");
        File.Exists(fixture.ProtectedPath).ShouldBeTrue("verification success or failure cannot authorize deletion of pre-existing output");
        (await File.ReadAllTextAsync(fixture.ProtectedPath)).ShouldBe(RealVerifierFixture.PrivateBytes);
        Directory.Exists(Path.Combine(fixture.Path, "obj")).ShouldBeFalse();
        Directory.Exists(Path.Combine(fixture.Project, "obj")).ShouldBeFalse();
    }

    private static ILandingGit RepositoryGit() => new LandingGit();

    private static readonly Lazy<RealVerifierFixture> RealVerifier = new(() => new RealVerifierFixture());

    // After the last case, whatever its outcome.
    [After(Class)]
    public static void DeleteRealVerifierFixture()
    {
        if (RealVerifier.IsValueCreated)
            RealVerifier.Value.Dispose();
    }

    /// <summary>The checkout and the output the V34 cases share.</summary>
    private sealed class RealVerifierFixture : IDisposable
    {
        public const string PrivateBytes = "pre-existing private bytes";
        private readonly ScratchGitRepo _repo = new("antiphon-land-real-verifier");
        private readonly string _output = OwnedTempRoot.CreateOwned();
        private DateTime? _firstBuild;

        public string Path => _repo.Path;
        public string Project => System.IO.Path.Combine(Path, "tests", "Antiphon.Tests");
        public string Marker => System.IO.Path.Combine(Path, "selected.txt");
        public string ProtectedPath => System.IO.Path.Combine(Path, "bin-land", "keep.txt");
        public string Artifacts => System.IO.Path.Combine(_output, "artifacts");

        public RealVerifierFixture()
        {
            try { WriteSource(); }
            catch
            {
                Dispose();
                throw;
            }
        }

        private void WriteSource()
        {
            Directory.CreateDirectory(Project);
            File.WriteAllText(System.IO.Path.Combine(Path, "Fixture.csproj"), """
                <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net9.0</TargetFramework>
                <EnableDefaultCompileItems>false</EnableDefaultCompileItems></PropertyGroup>
                <ItemGroup><ProjectReference Include="tests/Antiphon.Tests/Antiphon.Tests.csproj" /></ItemGroup></Project>
                """);
            File.WriteAllText(System.IO.Path.Combine(Project, "Antiphon.Tests.csproj"), """
                <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net9.0</TargetFramework>
                <OutputType>Exe</OutputType><IsTestProject>true</IsTestProject>
                <EnableMicrosoftTestingPlatformRunner>true</EnableMicrosoftTestingPlatformRunner>
                <ImplicitUsings>enable</ImplicitUsings></PropertyGroup><ItemGroup>
                <PackageReference Include="TUnit" Version="1.95.10" /></ItemGroup></Project>
                """);
            // A test outside the requested filter must never execute. A real selected method
            // writes a marker independently of the verifier's exit-code/TRX interpretation.
            File.WriteAllText(System.IO.Path.Combine(Project, "Tests.cs"), $$"""
                using TUnit.Core;
                [Category("Integration")]
                public sealed class VerificationProbe
                {
                    [Test] public void SelectedPass() => File.WriteAllText(@"{{Marker}}", "selected");
                    [Test] public void SelectedFailure() => throw new Exception("selected failure");
                    [Test] public void NeverSelected() => throw new Exception("filter was ignored");
                }
                """);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(ProtectedPath)!);
        }

        /// <summary>No case starts with another's marker, and each has its own private bytes to lose.</summary>
        public async Task BeginCaseAsync()
        {
            File.Delete(Marker);
            File.Exists(Marker).ShouldBeFalse();
            await File.WriteAllTextAsync(ProtectedPath, PrivateBytes);
        }

        public string[] ResultsDirectories() =>
            Directory.Exists(Artifacts) ? Directory.GetDirectories(Artifacts, "results-*") : [];

        /// <summary>The verifier wrote this output, and a later case's build found it up to date.</summary>
        public void AssertBuiltOnce()
        {
            var assembly = Directory.GetFiles(System.IO.Path.Combine(Artifacts, "bin", "Antiphon.Tests"), "Antiphon.Tests.dll", SearchOption.AllDirectories)
                .ShouldHaveSingleItem("the build wrote the output this fixture owns");
            var written = File.GetLastWriteTimeUtc(assembly);
            _firstBuild ??= written;
            written.ShouldBe(_firstBuild.Value, "the cases share one build from scratch");
        }

        public void Dispose()
        {
            OwnedTempRoot.Release(_output);
            _repo.Dispose();
        }
    }
}
