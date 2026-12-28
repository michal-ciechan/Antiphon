using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>The cases of <see cref="AgentTaskLandSourceFreshnessTests"/> that start real git. Two of them also run the
/// real verifier.</summary>
[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class AgentTaskLandSourceFreshnessRealGitTests
{
    [Test]
    [Category(Antiphon.TestSupport.TestClassificationMetadata.RealToolchain)]
    public async Task C488_DetachedFollowUpPublishesReviewedFix()
    {
        using var witness = RealBuildSlotWitness.Install();
        await using var h = new LandingSafetyHarness();
        var recording = ConfigureRealVerifier(h);
        await h.InitializeAsync();
        var library = Path.Combine(h.Fixture.Source, "src", "FreshnessProbe");
        var tests = Path.Combine(h.Fixture.Source, "tests", "Antiphon.Tests");
        Directory.CreateDirectory(library);
        Directory.CreateDirectory(tests);
        await File.WriteAllTextAsync(Path.Combine(h.Fixture.Source, "FreshnessProbe.slnx"),
            "<Solution><Project Path=\"src/FreshnessProbe/FreshnessProbe.csproj\" /><Project Path=\"tests/Antiphon.Tests/Antiphon.Tests.csproj\" /></Solution>\n");
        await File.WriteAllTextAsync(Path.Combine(library, "FreshnessProbe.csproj"),
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net9.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings></PropertyGroup></Project>\n");
        await File.WriteAllTextAsync(Path.Combine(library, "FreshnessDecision.cs"),
            "public static class FreshnessDecision { public static bool ApprovedFixIsPresent() => false; }\n");
        await File.WriteAllTextAsync(Path.Combine(tests, "Antiphon.Tests.csproj"),
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net9.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><IsTestProject>true</IsTestProject><EnableMicrosoftTestingPlatformRunner>true</EnableMicrosoftTestingPlatformRunner></PropertyGroup><ItemGroup><PackageReference Include=\"TUnit\" Version=\"1.95.10\" /><ProjectReference Include=\"../../src/FreshnessProbe/FreshnessProbe.csproj\" /><None Include=\"../../nonce.txt\" Link=\"nonce.txt\" CopyToOutputDirectory=\"PreserveNewest\" /><None Include=\"../../target.txt\" Link=\"target.txt\" CopyToOutputDirectory=\"PreserveNewest\" /></ItemGroup></Project>\n");
        await File.WriteAllTextAsync(Path.Combine(tests, "FreshnessProbeTests.cs"),
            "using TUnit.Core; public sealed class FreshnessProbeTests { [Test] public void ApprovedFixIsPresent() { if (!FreshnessDecision.ApprovedFixIsPresent()) throw new Exception(\"approved behavior absent\"); if (File.ReadAllText(\"nonce.txt\") != \"unique-b-fix\\n\") throw new Exception(\"B nonce absent\"); if (File.ReadAllText(\"target.txt\") != \"independent target content\\n\") throw new Exception(\"T content absent\"); } }\n");
        await h.Fixture.RequiredAsync(h.Fixture.Source, "add", ".");
        await h.Fixture.RequiredAsync(h.Fixture.Source, "commit", "-m", "buildable A with false behavior");
        await h.Fixture.RequiredAsync(h.Fixture.Source, "push", "origin", h.Fixture.SourceRef);
        var original = (await h.Fixture.RequiredAsync(h.Fixture.Source, "rev-parse", "HEAD")).Trim();
        var detached = Path.Combine(h.Fixture.Root, "trees", "follow-up");
        await h.Fixture.RequiredAsync(h.Fixture.Repository, "worktree", "add", "--detach", detached, original);
        await File.WriteAllTextAsync(Path.Combine(detached, "src", "FreshnessProbe", "FreshnessDecision.cs"),
            "public static class FreshnessDecision { public static bool ApprovedFixIsPresent() => true; }\n");
        await File.WriteAllTextAsync(Path.Combine(detached, "nonce.txt"), "unique-b-fix\n");
        await h.Fixture.RequiredAsync(detached, "add", ".");
        await h.Fixture.RequiredAsync(detached, "commit", "-m", "reviewed fix B");
        var b = (await h.Fixture.RequiredAsync(detached, "rev-parse", "HEAD")).Trim();
        await h.Fixture.RequiredAsync(detached, "push", "origin", $"HEAD:{h.Fixture.SourceRef}");
        (await h.Fixture.RequiredAsync(h.Fixture.Source, "rev-parse", "HEAD")).Trim().ShouldBe(original);
        var observer = new LandingGitFixture.FixtureGit(Path.Combine(h.Fixture.Root, "home"), h.Fixture.TaskId);
        var observedRef = "refs/antiphon-observer/source/" + Guid.NewGuid().ToString("N");
        (await observer.RunAsync(h.Fixture.Observer, ["fetch", "--no-tags", h.Fixture.Remote, h.Fixture.SourceRef + ":" + observedRef], CancellationToken.None))
            .Succeeded.ShouldBeTrue();
        (await observer.RunAsync(h.Fixture.Observer, ["rev-parse", "--verify", observedRef], CancellationToken.None))
            .Output.Trim().ShouldBe(b);

        await File.WriteAllTextAsync(Path.Combine(h.Fixture.Repository, "target.txt"), "independent target content\n");
        await h.Fixture.RequiredAsync(h.Fixture.Repository, "add", "target.txt");
        await h.Fixture.RequiredAsync(h.Fixture.Repository, "commit", "-m", "target T");
        await h.Fixture.RequiredAsync(h.Fixture.Repository, "push", "origin", h.Fixture.TargetRef);
        var t = (await h.Fixture.RequiredAsync(h.Fixture.Repository, "rev-parse", "HEAD")).Trim();

        const string filter = "/*/*/FreshnessProbeTests/ApprovedFixIsPresent";
        var queued = await h.RequestAsync(filter: filter, expectedSourceSha: b);
        queued.Status.ShouldBe("queued");
        await using (var db = h.CreateContext())
        {
            var request = await db.AgentTaskLandRequests.SingleAsync(r => r.Id == queued.RequestId);
            request.ExpectedSourceSha.ShouldBe(b);
            request.SourceResolutionState.ShouldBe(LandSourceResolutionState.None);
        }

        var run = await h.RunQueuedAsync();
        run.ShouldBe(LandRunResult.Complete);
        var op = await h.OperationAsync();
        op.ShouldNotBeNull();
        op!.OriginalSourceSha.ShouldBe(b);
        op.SourceLocalSha.ShouldBe(original);
        op.ReviewedSourceSha.ShouldBe(b);
        op.PreparationInputSha.ShouldBe(b);
        op.VerifiedSourceSha.ShouldNotBeNull($"reason={op.LastReason}; verifier={recording.LastResult?.Description}; calls={recording.Invocations.Count}");
        op.VerifiedSourceSha.ShouldNotBe(b);
        op.Publication.ShouldBe(LandPublicationOutcome.Landed);
        recording.Invocations.Count.ShouldBe(1);
        recording.Invocations[0].Filter.ShouldBe(filter);
        recording.Invocations[0].Worktree.ShouldBe(op.LandWorktreePath);
        recording.Invocations[0].Head.ShouldBe(op.VerifiedSourceSha);
        AssertFreshProbeReport(recording.Invocations[0].ArtifactsPath);
        var remoteB = await observer.RunAsync(h.Fixture.Remote, ["rev-parse", "--verify", h.Fixture.SourceRef + "^{commit}"], CancellationToken.None);
        remoteB.Output.Trim().ShouldBe(b);
        var targetObserved = "refs/antiphon-observer/target/" + Guid.NewGuid().ToString("N");
        (await observer.RunAsync(h.Fixture.Observer, ["fetch", "--no-tags", h.Fixture.Remote, h.Fixture.TargetRef + ":" + targetObserved], CancellationToken.None))
            .Succeeded.ShouldBeTrue();
        var show = await observer.RunAsync(h.Fixture.Observer, ["show", targetObserved + ":nonce.txt"], CancellationToken.None);
        show.Succeeded.ShouldBeTrue();
        show.Output.ShouldContain("unique-b-fix");
        (await observer.RunAsync(h.Fixture.Observer, ["merge-base", "--is-ancestor", op.VerifiedSourceSha!, targetObserved], CancellationToken.None))
            .Succeeded.ShouldBeTrue();
        (await observer.RunAsync(h.Fixture.Observer, ["merge-base", "--is-ancestor", t, targetObserved], CancellationToken.None))
            .Succeeded.ShouldBeTrue();
        (await observer.RunAsync(h.Fixture.Observer, ["reset", "--hard", targetObserved], CancellationToken.None))
            .Succeeded.ShouldBeTrue();
        var targetVerifier = new LandingVerifier(buildSlots: recording.BuildSlots);
        var targetArtifacts = Path.Combine(h.Fixture.Root, "target-verifier-artifacts");
        var targetCheck = await targetVerifier.VerifyAsync(h.Fixture.Observer, filter,
            new(h.Fixture.TaskId, op.Id, queued.RequestId, targetArtifacts), CancellationToken.None);
        targetCheck.Passed.ShouldBeTrue(targetCheck.Description);
        AssertFreshProbeReport(targetArtifacts);
        witness.AssertScriptNotInvoked();
        var slots = recording.BuildSlots.ShouldBeOfType<ImmediateBuildSlotGate>();
        slots.Acquires.ShouldBe(2);
        slots.Releases.ShouldBe(2);
    }

    [Test]
    [Category(Antiphon.TestSupport.TestClassificationMetadata.RealToolchain)]
    public async Task C494_DetachedFixVerifierFailurePreventsPublication()
    {
        using var witness = RealBuildSlotWitness.Install();
        await using var h = new LandingSafetyHarness();
        var recording = ConfigureRealVerifier(h);
        await h.InitializeAsync();
        var library = Path.Combine(h.Fixture.Source, "src", "FreshnessProbe");
        var tests = Path.Combine(h.Fixture.Source, "tests", "Antiphon.Tests");
        Directory.CreateDirectory(library);
        Directory.CreateDirectory(tests);
        await File.WriteAllTextAsync(Path.Combine(h.Fixture.Source, "FreshnessProbe.slnx"),
            "<Solution><Project Path=\"src/FreshnessProbe/FreshnessProbe.csproj\" /><Project Path=\"tests/Antiphon.Tests/Antiphon.Tests.csproj\" /></Solution>\n");
        await File.WriteAllTextAsync(Path.Combine(library, "FreshnessProbe.csproj"),
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net9.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings></PropertyGroup></Project>\n");
        await File.WriteAllTextAsync(Path.Combine(library, "FreshnessDecision.cs"),
            "public static class FreshnessDecision { public static bool ApprovedFixIsPresent() => false; }\n");
        await File.WriteAllTextAsync(Path.Combine(tests, "Antiphon.Tests.csproj"),
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net9.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><IsTestProject>true</IsTestProject><EnableMicrosoftTestingPlatformRunner>true</EnableMicrosoftTestingPlatformRunner></PropertyGroup><ItemGroup><PackageReference Include=\"TUnit\" Version=\"1.95.10\" /><ProjectReference Include=\"../../src/FreshnessProbe/FreshnessProbe.csproj\" /><None Include=\"../../nonce.txt\" Link=\"nonce.txt\" CopyToOutputDirectory=\"PreserveNewest\" /><None Include=\"../../target.txt\" Link=\"target.txt\" CopyToOutputDirectory=\"PreserveNewest\" /></ItemGroup></Project>\n");
        await File.WriteAllTextAsync(Path.Combine(tests, "FreshnessProbeTests.cs"),
            "using TUnit.Core; public sealed class FreshnessProbeTests { [Test] public void ApprovedFixIsPresent() { if (!FreshnessDecision.ApprovedFixIsPresent()) throw new Exception(\"approved behavior absent\"); if (File.ReadAllText(\"nonce.txt\") != \"unique-b-fix\\n\") throw new Exception(\"B nonce absent\"); if (File.ReadAllText(\"target.txt\") != \"independent target content\\n\") throw new Exception(\"T content absent\"); } }\n");
        await h.Fixture.RequiredAsync(h.Fixture.Source, "add", ".");
        await h.Fixture.RequiredAsync(h.Fixture.Source, "commit", "-m", "buildable A with false behavior");
        await h.Fixture.RequiredAsync(h.Fixture.Source, "push", "origin", h.Fixture.SourceRef);
        var a = (await h.Fixture.RequiredAsync(h.Fixture.Source, "rev-parse", "HEAD")).Trim();
        var detached = Path.Combine(h.Fixture.Root, "trees", "failing-follow-up");
        await h.Fixture.RequiredAsync(h.Fixture.Repository, "worktree", "add", "--detach", detached, a);
        await File.WriteAllTextAsync(Path.Combine(detached, "nonce.txt"), "unique-b-fix\n");
        await h.Fixture.RequiredAsync(detached, "add", "nonce.txt");
        await h.Fixture.RequiredAsync(detached, "commit", "-m", "reviewed B still has failing behavior");
        var b = (await h.Fixture.RequiredAsync(detached, "rev-parse", "HEAD")).Trim();
        await h.Fixture.RequiredAsync(detached, "push", "origin", $"HEAD:{h.Fixture.SourceRef}");
        await File.WriteAllTextAsync(Path.Combine(h.Fixture.Repository, "target.txt"), "independent target content\n");
        await h.Fixture.RequiredAsync(h.Fixture.Repository, "add", "target.txt");
        await h.Fixture.RequiredAsync(h.Fixture.Repository, "commit", "-m", "target T");
        await h.Fixture.RequiredAsync(h.Fixture.Repository, "push", "origin", h.Fixture.TargetRef);
        var t = (await h.Fixture.RequiredAsync(h.Fixture.Remote, "rev-parse", h.Fixture.TargetRef)).Trim();
        const string filter = "/*/*/FreshnessProbeTests/ApprovedFixIsPresent";
        await h.RequestAsync(filter: filter, expectedSourceSha: b);
        await h.RunQueuedAsync();
        var op = (await h.OperationAsync()).ShouldNotBeNull();
        op.OriginalSourceSha.ShouldBe(b);
        op.SourceLocalSha.ShouldBe(a);
        op.LastReason.ShouldBe("verification_failed");
        op.VerifiedSourceSha.ShouldBeNull();
        new AgentTaskLandingState().HasPublication(op).ShouldBeFalse();
        recording.Invocations.Count.ShouldBe(1);
        recording.Invocations[0].Filter.ShouldBe(filter);
        recording.Invocations[0].Worktree.ShouldBe(op.LandWorktreePath);
        recording.LastResult.ShouldNotBeNull().Passed.ShouldBeFalse();
        var reports = Directory.GetFiles(recording.Invocations[0].ArtifactsPath,
            "landing-verification.trx", SearchOption.AllDirectories);
        reports.Length.ShouldBe(1);
        var xml = System.Xml.Linq.XDocument.Load(reports[0]);
        var counters = xml.Descendants().Single(e => e.Name.LocalName == "Counters");
        counters.Attribute("executed")?.Value.ShouldBe("1");
        counters.Attribute("failed")?.Value.ShouldBe("1");
        (await h.Fixture.RequiredAsync(h.Fixture.Remote, "rev-parse", h.Fixture.TargetRef)).Trim().ShouldBe(t);
        (await h.Fixture.RequiredAsync(h.Fixture.Source, "rev-parse", "HEAD")).Trim().ShouldBe(a);
        (await h.Fixture.RequiredAsync(h.Fixture.Remote, "rev-parse", h.Fixture.SourceRef)).Trim().ShouldBe(b);
        h.Fixture.Git.Trace.Any(command => command[0] == "push"
            && command[^1].EndsWith(":" + h.Fixture.TargetRef, StringComparison.Ordinal)).ShouldBeFalse();
        witness.AssertScriptNotInvoked();
        var slots = recording.BuildSlots.ShouldBeOfType<ImmediateBuildSlotGate>();
        slots.Acquires.ShouldBe(1);
        slots.Releases.ShouldBe(1);
    }

    [Test]
    public async Task C488_StaleApprovalRefusesDetachedFix()
    {
        await using var h = new LandingSafetyHarness();
        await h.InitializeAsync();
        var a = (await h.Fixture.RequiredAsync(h.Fixture.Source, "rev-parse", "HEAD")).Trim();
        var detached = Path.Combine(h.Fixture.Root, "trees", "follow-up-stale");
        await h.Fixture.RequiredAsync(h.Fixture.Repository, "worktree", "add", "--detach", detached, a);
        await File.WriteAllTextAsync(Path.Combine(detached, "nonce.txt"), "unique-b-fix\n");
        await h.Fixture.RequiredAsync(detached, "add", ".");
        await h.Fixture.RequiredAsync(detached, "commit", "-m", "unreviewed B");
        var b = (await h.Fixture.RequiredAsync(detached, "rev-parse", "HEAD")).Trim();
        await h.Fixture.RequiredAsync(detached, "push", "origin", $"HEAD:{h.Fixture.SourceRef}");

        var queued = await h.RequestAsync(expectedSourceSha: a);
        var run = await h.RunQueuedAsync();
        run.ShouldBe(LandRunResult.Complete);
        await using var db = h.CreateContext();
        var request = await db.AgentTaskLandRequests.SingleAsync(r => r.Id == queued.RequestId);
        request.State.ShouldBe(LandRequestState.Completed);
        request.SourceRefusalReason.ShouldBe("reviewed_source_mismatch");
        request.ExpectedSourceSha.ShouldBe(a);
        request.LocalBeforeSha.ShouldBe(a);
        request.RemoteSourceSha.ShouldBe(b);
        request.CandidateSourceSha.ShouldBe(b);
        (await db.AgentTaskLandings.CountAsync(o => o.TaskId == h.Fixture.TaskId)).ShouldBe(0);
        (await h.Fixture.RequiredAsync(h.Fixture.Source, "rev-parse", "HEAD")).Trim().ShouldBe(a);
        var remote = await h.Fixture.RequiredAsync(h.Fixture.Remote, "rev-parse", "--verify", h.Fixture.SourceRef + "^{commit}");
        remote.Trim().ShouldBe(b);
    }

    [Test]
    public async Task C488_StaleApprovalStopsBeforeFf() => await C488_StaleApprovalRefusesDetachedFix();

    [Test]
    public async Task C488_DetachedFollowUpRequiresFetch()
    {
        await using var fixture = new LandingGitFixture();
        await fixture.InitializeAsync();
        var reader = new LandingGitFixture.FixtureGit(Path.Combine(fixture.Root, "home"), fixture.TaskId);
        async Task<string> ArrangeReadAsync(string repository, params string[] args)
        {
            var result = await reader.RunAsync(repository, args, CancellationToken.None);
            result.Succeeded.ShouldBeTrue(result.Diagnostic);
            return result.Output.Trim();
        }

        var a = fixture.SeedSha;
        var trackingRef = "refs/remotes/origin/" + fixture.SourceRef["refs/heads/".Length..];
        (await ArrangeReadAsync(fixture.Repository, "rev-parse", "--verify", fixture.SourceRef)).ShouldBe(a);
        (await ArrangeReadAsync(fixture.Repository, "rev-parse", "--verify", trackingRef)).ShouldBe(a);
        (await ArrangeReadAsync(fixture.Observer, "rev-parse", "HEAD")).ShouldBe(a);
        File.Exists(Path.Combine(fixture.Observer, ".git", "objects", "info", "alternates")).ShouldBeFalse();
        await ArrangeReadAsync(fixture.Observer, "checkout", "--detach", a);
        var nonce = "c802-independent-" + Guid.NewGuid().ToString("N") + "\n";
        await File.WriteAllTextAsync(Path.Combine(fixture.Observer, "nonce.txt"), nonce);
        await ArrangeReadAsync(fixture.Observer, "add", "nonce.txt");
        await ArrangeReadAsync(fixture.Observer, "commit", "-m", "independent remote B");
        var b = await ArrangeReadAsync(fixture.Observer, "rev-parse", "HEAD");
        b.ShouldNotBe(a);
        await ArrangeReadAsync(fixture.Observer, "push", "origin", "HEAD:" + fixture.SourceRef);
        (await ArrangeReadAsync(fixture.Remote, "rev-parse", "--verify", fixture.SourceRef + "^{commit}")).ShouldBe(b);
        (await ArrangeReadAsync(fixture.Repository, "rev-parse", "HEAD")).ShouldBe(a);
        (await ArrangeReadAsync(fixture.Source, "rev-parse", "HEAD")).ShouldBe(a);
        (await ArrangeReadAsync(fixture.Repository, "rev-parse", "--verify", fixture.SourceRef)).ShouldBe(a);
        (await ArrangeReadAsync(fixture.Repository, "rev-parse", "--verify", trackingRef)).ShouldBe(a);
        var absent = await reader.RunAsync(fixture.Repository, ["cat-file", "-e", b + "^{commit}"], CancellationToken.None);
        absent.Succeeded.ShouldBeFalse("B must be absent from the canonical object store before observation");

        var prefix = $"refs/antiphon/land/{fixture.TaskId:N}/{Guid.NewGuid():N}/source-observed";
        var observed = await fixture.Git.ObserveSourceAsync(fixture.Repository, fixture.SourceRef, prefix, CancellationToken.None);
        observed.Accepted.ShouldBeTrue(observed.Reason);
        observed.Reason.ShouldBeNull();
        observed.Sha.ShouldBe(b);
        observed.Fingerprint.ShouldNotBeNull().Length.ShouldBe(64);
        var pin = observed.ObservationRef.ShouldNotBeNull();
        pin.StartsWith(prefix + "/", StringComparison.Ordinal).ShouldBeTrue();

        var resolved = await reader.RunAsync(fixture.Repository, ["rev-parse", "--verify", pin + "^{commit}"], CancellationToken.None);
        resolved.Succeeded.ShouldBeTrue(resolved.Diagnostic);
        resolved.Output.Trim().ShouldBe(b);
        var present = await reader.RunAsync(fixture.Repository, ["cat-file", "-e", b + "^{commit}"], CancellationToken.None);
        present.Succeeded.ShouldBeTrue(present.Diagnostic);
        var content = await reader.RunAsync(fixture.Repository, ["show", pin + ":nonce.txt"], CancellationToken.None);
        content.Succeeded.ShouldBeTrue(content.Diagnostic);
        content.Output.ShouldBe(nonce);
        (await ArrangeReadAsync(fixture.Repository, "rev-parse", "HEAD")).ShouldBe(a);
        (await ArrangeReadAsync(fixture.Source, "rev-parse", "HEAD")).ShouldBe(a);
        (await ArrangeReadAsync(fixture.Repository, "rev-parse", "--verify", fixture.SourceRef)).ShouldBe(a);
        (await ArrangeReadAsync(fixture.Repository, "rev-parse", "--verify", trackingRef)).ShouldBe(a);
        (await ArrangeReadAsync(fixture.Remote, "rev-parse", "--verify", fixture.SourceRef + "^{commit}")).ShouldBe(b);
        var fetches = fixture.Git.Commands.Where(c => c.Directory == fixture.Repository
            && c.Arguments.Length > 0 && c.Arguments[0] == "fetch").ToArray();
        fetches.Length.ShouldBe(1);
        fetches[0].Arguments.ShouldBe(["fetch", "--no-tags", "--no-write-fetch-head", fixture.Remote,
            fixture.SourceRef + ":" + pin]);
    }

    [Test]
    [Arguments(AgentTaskRole.Plan)]
    [Arguments(AgentTaskRole.TestDesign)]
    public async Task C498_NonReviewedRoleLandsDocsOnlyAgainstRealRemote(AgentTaskRole role)
    {
        await using var h = new LandingSafetyHarness();
        await h.InitializeAsync();
        var sha = await h.AddDocsOnlySourceAsync();
        await h.SetRoleAsync(role, null);
        var queued = await h.RequestAsync(expectedSourceSha: sha);
        queued.Status.ShouldBe("queued");
        (await h.RunQueuedAsync()).ShouldBe(LandRunResult.Complete);
        var op = await h.OperationAsync();
        op.ShouldNotBeNull();
        op!.Publication.ShouldBe(LandPublicationOutcome.Landed);
        (await h.Fixture.RequiredAsync(h.Fixture.Remote, "rev-parse", "refs/heads/master")).Trim().ShouldBe(op.VerifiedSourceSha);
        await h.Fixture.AssertRemoteSourceAsync();
    }

    [Test]
    public async Task C642_TargetSwitchedIntoExistingWorktreeMidLandIsSeenBeforeUpdateRef()
    {
        // CARD-0642 R1 repair: switching an EXISTING worktree onto the target moves only that worktree's
        // HEAD file, not the <common>/worktrees stamp. The checkout decision behind update-ref must be
        // a fresh read, never a cached one (CARD-0688: the HEAD files, read after publication).
        await using var h = new LandingSafetyHarness();
        await h.InitializeAsync();
        await h.AddSourceAsync();
        await h.Fixture.RequiredAsync(h.Fixture.Repository, "checkout", "--detach");
        var other = Path.Combine(h.Fixture.Root, "trees", "other");
        await h.Fixture.RequiredAsync(h.Fixture.Repository, "worktree", "add", "--detach", other, h.Fixture.TargetRef);
        var targetBefore = (await h.Fixture.RequiredAsync(h.Fixture.Repository, "rev-parse", h.Fixture.TargetRef)).Trim();
        await using (var db = h.CreateContext())
        {
            // A filter forces the verifier (no base_unchanged skip), which is the mid-land window.
            var task = await db.AgentTasks.SingleAsync(t => t.Id == h.Fixture.TaskId);
            task.LandVerifyFilter = "/*/*/Fixture/*";
            await db.SaveChangesAsync();
        }
        // Another process: an independent Git instance, so the land's own-mutation invalidation never sees it.
        var outsider = new LandingGitFixture.FixtureGit(Path.Combine(h.Fixture.Root, "home"), h.Fixture.TaskId);
        h.Verifier.Barrier = async () =>
            (await outsider.RunAsync(other, ["checkout", "master"], CancellationToken.None)).Succeeded.ShouldBeTrue();
        h.Fixture.Git.Trace.Clear();

        await h.RunAsync();

        h.Verifier.Calls.ShouldBe(1);
        h.Fixture.Git.Trace.Where(a => a.Length > 0 && a[0] == "update-ref" && a.Contains(h.Fixture.TargetRef))
            .Select(a => string.Join(' ', a)).ShouldBeEmpty("update-ref must never move a target another worktree has checked out");
        (await h.Fixture.RequiredAsync(h.Fixture.Repository, "rev-parse", h.Fixture.TargetRef)).Trim().ShouldBe(targetBefore);
        (await outsider.RunAsync(other, ["symbolic-ref", "-q", "HEAD"], CancellationToken.None)).Output.Trim().ShouldBe(h.Fixture.TargetRef);
        (await outsider.RunAsync(other, ["status", "--porcelain=v1", "-z", "--untracked-files=all"], CancellationToken.None))
            .Output.ShouldBeEmpty("the other worktree's index and tree must not be left behind a moved branch");
        var op = (await h.OperationAsync()).ShouldNotBeNull();
        // CARD-0688 D-4/D-5: the push comes first; the canonical step's HEAD-file read (repeated as the last check
        // before the mutation) sees the switched worktree and records a residue instead of moving the target.
        op.RemoteConfirmedAt.ShouldNotBeNull();
        op.CanonicalAdvanceReason.ShouldBe("target_checked_out_elsewhere");
        op.LocalTargetAfterSha.ShouldBeNull();
        h.Fixture.Git.Trace.ShouldNotContain(a => a.Contains("merge") && a.Contains("--ff-only"));
        await h.Fixture.AssertRemoteSourceAsync();
    }

    [Test]
    public async Task C642_TargetSwitchedDuringTargetAdvanceAncestryIsSeenBeforeUpdateRef()
    {
        // CARD-0642 R1 repair 2 (review d36aeec1 D2): the fresh listing must be the LAST check before
        // update-ref. Another process switches an existing worktree onto the target while the protocol
        // runs the target-advance merge-base --is-ancestor; that switch must still refuse the advance.
        await using var h = new LandingSafetyHarness();
        await h.InitializeAsync();
        await h.AddSourceAsync();
        await h.Fixture.RequiredAsync(h.Fixture.Repository, "checkout", "--detach");
        var other = Path.Combine(h.Fixture.Root, "trees", "other");
        await h.Fixture.RequiredAsync(h.Fixture.Repository, "worktree", "add", "--detach", other, h.Fixture.TargetRef);
        var targetBefore = (await h.Fixture.RequiredAsync(h.Fixture.Repository, "rev-parse", h.Fixture.TargetRef)).Trim();
        // Another process: an independent Git instance, so the land's own-mutation invalidation never sees it.
        var outsider = new LandingGitFixture.FixtureGit(Path.Combine(h.Fixture.Root, "home"), h.Fixture.TaskId);
        var switched = 0;
        h.Fixture.Git.BeforeCommand = async (_, args) =>
        {
            // After the prepared pin, only the target-advance ancestry asks whether the current target is an
            // ancestor of another commit (the source resolver asks the same shape earlier, before any pin).
            if (args.Count == 4 && args[0] == "merge-base" && args[1] == "--is-ancestor"
                && args[2] == targetBefore && args[3] != targetBefore
                && h.Fixture.Git.Trace.Any(a => a.Length > 1 && a[0] == "update-ref" && a[1].EndsWith("/prepared", StringComparison.Ordinal))
                && Interlocked.Exchange(ref switched, 1) == 0)
                (await outsider.RunAsync(other, ["checkout", "master"], CancellationToken.None)).Succeeded.ShouldBeTrue();
            return null;
        };
        h.Fixture.Git.Trace.Clear();

        await h.RunAsync();

        switched.ShouldBe(1, "the switch must happen on the target-advance ancestry command");
        h.Fixture.Git.Trace.Where(a => a.Length > 0 && a[0] == "update-ref" && a.Contains(h.Fixture.TargetRef))
            .Select(a => string.Join(' ', a)).ShouldBeEmpty("update-ref must never move a target another worktree has checked out");
        (await h.Fixture.RequiredAsync(h.Fixture.Repository, "rev-parse", h.Fixture.TargetRef)).Trim().ShouldBe(targetBefore);
        (await outsider.RunAsync(other, ["symbolic-ref", "-q", "HEAD"], CancellationToken.None)).Output.Trim().ShouldBe(h.Fixture.TargetRef);
        (await outsider.RunAsync(other, ["status", "--porcelain=v1", "-z", "--untracked-files=all"], CancellationToken.None))
            .Output.ShouldBeEmpty("the other worktree's index and tree must not be left behind a moved branch");
        var op = (await h.OperationAsync()).ShouldNotBeNull();
        // CARD-0688 D-4/D-5: the push comes first; the canonical step's HEAD-file read (repeated as the last check
        // before the mutation) sees the switched worktree and records a residue instead of moving the target.
        op.RemoteConfirmedAt.ShouldNotBeNull();
        op.CanonicalAdvanceReason.ShouldBe("target_checked_out_elsewhere");
        op.LocalTargetAfterSha.ShouldBeNull();
        h.Fixture.Git.Trace.ShouldNotContain(a => a.Contains("merge") && a.Contains("--ff-only"));
        await h.Fixture.AssertRemoteSourceAsync();
    }

    // The outer run already holds a host build slot. build-slot.ps1 on PATH exits 97 if invoked, and
    // ANTIPHON_BUILD_SLOTS_URL is not a URI, so constructing the real runner gate fails immediately.
    private sealed class RealBuildSlotWitness : IDisposable
    {
        private static readonly SemaphoreSlim Gate = new(1, 1);
        private readonly string _root;
        private readonly string _marker;
        private readonly string? _path;
        private readonly string? _slotsUrl;
        private bool _disposed;

        private RealBuildSlotWitness(string root, string marker, string? path, string? slotsUrl)
        {
            _root = root;
            _marker = marker;
            _path = path;
            _slotsUrl = slotsUrl;
        }

        public static RealBuildSlotWitness Install()
        {
            Gate.Wait();
            try
            {
                var root = Path.Combine(Path.GetTempPath(), "antiphon-real-slot-witness-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(root);
                var marker = Path.Combine(root, "invoked.txt");
                var script = Path.Combine(root, "build-slot.ps1");
                File.WriteAllText(script,
                    "#!/bin/sh\n" +
                    "echo \"REAL build-slot.ps1 invoked: $*\" >&2\n" +
                    "printf '%s\\n' \"$*\" >> '" + marker + "'\n" +
                    "exit 97\n");
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                var previousPath = Environment.GetEnvironmentVariable("PATH");
                var previousUrl = Environment.GetEnvironmentVariable("ANTIPHON_BUILD_SLOTS_URL");
                Environment.SetEnvironmentVariable("PATH", root + Path.PathSeparator + previousPath);
                Environment.SetEnvironmentVariable("ANTIPHON_BUILD_SLOTS_URL", "refuse-real-build-slot");
                return new RealBuildSlotWitness(root, marker, previousPath, previousUrl);
            }
            catch
            {
                Gate.Release();
                throw;
            }
        }

        public void AssertScriptNotInvoked() =>
            File.Exists(_marker).ShouldBeFalse("the real build-slot.ps1 must not run inside a slot-holding test");

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Environment.SetEnvironmentVariable("PATH", _path);
            Environment.SetEnvironmentVariable("ANTIPHON_BUILD_SLOTS_URL", _slotsUrl);
            try { Directory.Delete(_root, true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            Gate.Release();
        }
    }

    // Grants immediately. The real SessionRunnerBuildSlotGate would take a second host lease
    // while this test run already holds one.
    private sealed class ImmediateBuildSlotGate : IBuildSlotGate
    {
        public int Acquires { get; private set; }
        public int Releases { get; private set; }

        public Task<BuildSlotHold> AcquireAsync(string label, Action<string> report, CancellationToken ct)
        {
            Acquires++;
            report("BUILD SLOT unlimited maxcpucount=2");
            return Task.FromResult(new BuildSlotHold(BuildSlotHoldOutcome.Unlimited, null, 2, TimeSpan.Zero));
        }

        public Task ReleaseAsync(BuildSlotHold hold, Action<string> report, CancellationToken ct)
        {
            Releases++;
            return Task.CompletedTask;
        }
    }

    private static RecordingRealVerifier ConfigureRealVerifier(LandingSafetyHarness h)
    {
        var recorder = new RecordingRealVerifier(h.Fixture.Git, h.Fixture.Root);
        var slots = new ImmediateBuildSlotGate();
        h.ConfigureServices = services =>
        {
            services.RemoveAll<ILandingVerifier>();
            services.AddSingleton<IBuildSlotGate>(slots);
            services.AddSingleton<ILandingVerifier>(_ =>
            {
                recorder.BuildSlots = slots;
                recorder.Inner = new LandingVerifier(buildSlots: slots);
                return recorder;
            });
        };
        return recorder;
    }

    private static void AssertFreshProbeReport(string artifactsPath)
    {
        var reports = Directory.GetFiles(artifactsPath, "landing-verification.trx", SearchOption.AllDirectories);
        reports.Length.ShouldBe(1);
        var xml = System.Xml.Linq.XDocument.Load(reports[0]);
        var counters = xml.Descendants().Single(e => e.Name.LocalName == "Counters");
        counters.Attribute("executed")?.Value.ShouldBe("1");
        counters.Attribute("passed")?.Value.ShouldBe("1");
        counters.Attribute("failed")?.Value.ShouldBe("0");
        xml.Descendants().Any(e => e.Name.LocalName == "TestMethod"
            && e.Attribute("name")?.Value == "ApprovedFixIsPresent"
            && e.Attribute("className")?.Value.Contains("FreshnessProbeTests") == true).ShouldBeTrue();
    }

    private sealed class RecordingRealVerifier(ILandingGit git, string root) : ILandingVerifier
    {
        public IBuildSlotGate BuildSlots { get; set; } = null!;
        public LandingVerifier Inner { get; set; } = null!;
        public LandingVerification? LastResult { get; private set; }
        public List<(string Worktree, string? Filter, string Head, string ArtifactsPath)> Invocations { get; } = [];

        public Task<LandingVerification> VerifyAsync(string worktree, string? filter, CancellationToken ct) =>
            VerifyAsync(worktree, filter, new(Guid.Empty, Guid.Empty, null), ct);

        public async Task<LandingVerification> VerifyAsync(string worktree, string? filter,
            LandingVerificationCorrelation correlation, CancellationToken ct)
        {
            var head = await git.RunAsync(worktree, ["rev-parse", "--verify", "HEAD"], ct);
            head.Succeeded.ShouldBeTrue();
            var artifacts = Path.Combine(root, "verify-artifacts", Guid.NewGuid().ToString("N"));
            Invocations.Add((worktree, filter, head.Output.Trim(), artifacts));
            // These probes inspect their own fresh TRX, rather than the shared artifact cache.
            LastResult = await Inner.VerifyAsync(worktree, filter,
                correlation with { ArtifactsPath = artifacts, CommonDirectory = null }, ct);
            return LastResult;
        }
    }
}
