using System.Text;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.Tests.Scripts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;
using static Antiphon.Tests.Application.DelegationWorktreeTests;

namespace Antiphon.Tests.Application;

/// <summary>
/// FT-5. An index-only rebase conflict is regenerated from the merged tree.
/// A second conflicted path and a generator failure refuse. CARD-2706: a clean rebase regenerates only when the
/// landed change moves a builder input.
/// </summary>
[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
[Category("Slow")]
public class LandGeneratedArtifactTests
{
    private const string SampleTests =
        "namespace Fixture;\n\npublic class SampleTests\n{\n    public void Holds()\n    {\n    }\n}\n";

    [Test]
    public async Task Index_only_conflict_lands_regenerated_bytes()
    {
        var regenerator = new BuilderRegenerator();
        await using var world = await World.CreateAsync("index", regenerator);
        await File.WriteAllTextAsync(Path.Combine(world.Task.WorktreePath!, DerivedImpactIndexRegen.RelativePath), "candidate-index\n");
        await File.WriteAllTextAsync(Path.Combine(world.Task.WorktreePath!, "notes.md"), "kept\n");
        await RequiredGitAsync(world.Task.WorktreePath!, "add", DerivedImpactIndexRegen.RelativePath, "notes.md");
        await RequiredGitAsync(world.Task.WorktreePath!, "commit", "-m", "candidate edits");
        await world.Repo.CommitFileAsync(DerivedImpactIndexRegen.RelativePath, "target-index\n");
        await world.Repo.GitAsync("push", "origin", "master");
        var (request, sourceSha, _, _, sourceFullRef) = await PublishAndRequestAsync(world.Land, world.Task);

        (await world.Land.RunAsync(world.Task.Id, null, CancellationToken.None)).ShouldBe(LandRunResult.Complete);

        regenerator.Calls.ShouldBe(1);
        var operation = await AssertBoundOperationAsync(world.Db, world.Task.Id, request.RequestId, sourceSha, sourceFullRef);
        operation.Publication.ShouldBe(LandPublicationOutcome.Landed);
        var sha = operation.RebasedSourceSha;
        sha.ShouldNotBeNull();
        (await RequiredGitAsync(world.Remote.Path, "rev-parse", "master")).Trim().ShouldBe(sha);
        (await RequiredGitAsync(world.Remote.Path, "log", "-1", "--format=%s", sha)).Trim()
            .ShouldBe(DerivedImpactIndexRegen.CommitMessage);
        (await RequiredGitAsync(world.Remote.Path, "show", sha + "^:notes.md")).ShouldBe("kept\n");
        (await RequiredGitAsync(world.Remote.Path, "show", sha + "^:tests/derived-impact-index.json")).ShouldBe("target-index\n");
        (await RequiredGitAsync(world.Remote.Path, "diff-tree", "--no-commit-id", "--name-only", "-r", sha)).Trim()
            .ShouldBe(DerivedImpactIndexRegen.RelativePath);
        var actual = await RequiredGitAsync(world.Remote.Path, "cat-file", "-p", sha + ":" + DerivedImpactIndexRegen.RelativePath);
        actual.ShouldBe(Encoding.UTF8.GetString(DerivedImpactIndexBuilder.Build(world.Repo.Path).Utf8));
        if (operation.LandWorktreePath is { } land && Directory.Exists(land))
            (await RequiredGitAsync(land, "rev-parse", "HEAD")).Trim().ShouldBe(sha);
    }

    [Test]
    public async Task Index_and_another_file_still_refuses()
    {
        var regenerator = new BuilderRegenerator();
        await using var world = await World.CreateAsync("mixed", regenerator);
        await File.WriteAllTextAsync(Path.Combine(world.Task.WorktreePath!, DerivedImpactIndexRegen.RelativePath), "candidate-index\n");
        await File.WriteAllTextAsync(Path.Combine(world.Task.WorktreePath!, "notes.md"), "candidate\n");
        await RequiredGitAsync(world.Task.WorktreePath!, "add", DerivedImpactIndexRegen.RelativePath, "notes.md");
        await RequiredGitAsync(world.Task.WorktreePath!, "commit", "-m", "candidate edits");
        await world.Repo.CommitFileAsync(DerivedImpactIndexRegen.RelativePath, "target-index\n");
        await world.Repo.CommitFileAsync("notes.md", "target\n");
        await world.Repo.GitAsync("push", "origin", "master");
        var target = (await RequiredGitAsync(world.Remote.Path, "rev-parse", "master")).Trim();
        var (request, sourceSha, _, _, sourceFullRef) = await PublishAndRequestAsync(world.Land, world.Task);

        (await world.Land.RunAsync(world.Task.Id, null, CancellationToken.None)).ShouldBe(LandRunResult.Complete);

        regenerator.Calls.ShouldBe(0);
        var operation = await AssertBoundOperationAsync(world.Db, world.Task.Id, request.RequestId, sourceSha, sourceFullRef);
        operation.LastReason.ShouldBe("rebase_conflict");
        operation.Publication.ShouldNotBe(LandPublicationOutcome.Landed);
        (await AssertRequestAsync(world.Db, world.Task.Id, request.RequestId, sourceSha, sourceFullRef)).State
            .ShouldBe(LandRequestState.NeedsResolution);
        var conflict = await world.Db.AgentTaskEvents.AsNoTracking().SingleAsync(e => e.AgentTaskId == world.Task.Id
            && e.Type == AgentTaskEventType.Conflicted);
        conflict.Detail.ShouldNotContain(DerivedImpactIndexRegen.FailurePrefix);
        (await RequiredGitAsync(world.Remote.Path, "rev-parse", "master")).Trim().ShouldBe(target);
    }

    [Test]
    public async Task Generator_failure_refuses_index_regen_failed()
    {
        var regenerator = new FailingRegenerator();
        await using var world = await World.CreateAsync("fail", regenerator);
        await File.WriteAllTextAsync(Path.Combine(world.Task.WorktreePath!, DerivedImpactIndexRegen.RelativePath), "candidate-index\n");
        await RequiredGitAsync(world.Task.WorktreePath!, "add", DerivedImpactIndexRegen.RelativePath);
        await RequiredGitAsync(world.Task.WorktreePath!, "commit", "-m", "candidate index");
        await world.Repo.CommitFileAsync(DerivedImpactIndexRegen.RelativePath, "target-index\n");
        await world.Repo.GitAsync("push", "origin", "master");
        var target = (await RequiredGitAsync(world.Remote.Path, "rev-parse", "master")).Trim();
        var (request, sourceSha, _, _, sourceFullRef) = await PublishAndRequestAsync(world.Land, world.Task);

        (await world.Land.RunAsync(world.Task.Id, null, CancellationToken.None)).ShouldBe(LandRunResult.Complete);

        regenerator.Calls.ShouldBe(1);
        var operation = await AssertBoundOperationAsync(world.Db, world.Task.Id, request.RequestId, sourceSha, sourceFullRef);
        operation.LastReason.ShouldBe("rebase_conflict");
        operation.Publication.ShouldNotBe(LandPublicationOutcome.Landed);
        (await AssertRequestAsync(world.Db, world.Task.Id, request.RequestId, sourceSha, sourceFullRef)).State
            .ShouldBe(LandRequestState.NeedsResolution);
        var conflict = await world.Db.AgentTaskEvents.AsNoTracking().SingleAsync(e => e.AgentTaskId == world.Task.Id
            && e.Type == AgentTaskEventType.Conflicted);
        conflict.Detail.ShouldContain("index-regen-failed:nonzero");
        var outcome = await world.Db.StageOutcomes.AsNoTracking().SingleAsync(o => o.SubjectTaskId == world.Task.Id
            && o.Stage == OrchestrationStage.Rebase);
        outcome.Detail.ShouldContain("index-regen-failed:nonzero");
        (await RequiredGitAsync(world.Remote.Path, "rev-parse", "master")).Trim().ShouldBe(target);
    }

    // CARD-2723 D-1: "no SDK" is only `dotnet --list-sdks` exiting 0 with an empty list, answered here by the child seam.
    [Test]
    public async Task Missing_selected_sdk_names_toolchain_in_conflict_and_status()
    {
        const string reason = "index-regen-unavailable:dotnet-sdk";
        var children = new NoSdkChildren();
        await using var world = await World.CreateAsync("no-sdk", new DerivedImpactIndexRegenerator(null, children.RunAsync),
            seedDriver: true);
        await SeedIndexConflictAsync(world);
        var target = (await RequiredGitAsync(world.Remote.Path, "rev-parse", "master")).Trim();
        var (request, sourceSha, _, _, sourceFullRef) = await PublishAndRequestAsync(world.Land, world.Task);

        (await world.Land.RunAsync(world.Task.Id, null, CancellationToken.None)).ShouldBe(LandRunResult.Complete);

        var operation = await AssertBoundOperationAsync(world.Db, world.Task.Id, request.RequestId, sourceSha, sourceFullRef);
        operation.Phase.ShouldBe(LandPhase.Refused);
        operation.Publication.ShouldNotBe(LandPublicationOutcome.Landed);
        LandingEvidenceDto.From(operation).Reason.ShouldBe(reason);
        (await AssertRequestAsync(world.Db, world.Task.Id, request.RequestId, sourceSha, sourceFullRef)).State
            .ShouldBe(LandRequestState.NeedsResolution);
        var conflict = await world.Db.AgentTaskEvents.AsNoTracking().SingleAsync(e => e.AgentTaskId == world.Task.Id
            && e.Type == AgentTaskEventType.Conflicted);
        conflict.Detail.ShouldContain(reason);
        var outcome = await world.Db.StageOutcomes.AsNoTracking().SingleAsync(o => o.SubjectTaskId == world.Task.Id
            && o.Stage == OrchestrationStage.Rebase);
        outcome.Detail.ShouldContain(reason);
        (await RequiredGitAsync(world.Remote.Path, "rev-parse", "master")).Trim().ShouldBe(target);
        children.Lines.ShouldBe(["dotnet --list-sdks"]);
    }

    // CARD-2723 A-4 on the index-only conflict path: a timeout is a plain refusal, no NeedsResolution and no Merge helper.
    [Test]
    public async Task Index_only_conflict_regeneration_timeout_refuses_without_a_merge_helper()
    {
        var regenerator = new FailingRegenerator("timeout");
        await using var world = await World.CreateAsync("conflict-timeout", regenerator);
        await SeedIndexConflictAsync(world);
        var target = (await RequiredGitAsync(world.Remote.Path, "rev-parse", "master")).Trim();
        var (request, sourceSha, _, _, sourceFullRef) = await PublishAndRequestAsync(world.Land, world.Task);

        (await world.Land.RunAsync(world.Task.Id, null, CancellationToken.None)).ShouldBe(LandRunResult.Complete);

        regenerator.Calls.ShouldBe(1);
        var operation = await AssertBoundOperationAsync(world.Db, world.Task.Id, request.RequestId, sourceSha, sourceFullRef);
        operation.Phase.ShouldBe(LandPhase.Refused);
        operation.LastReason.ShouldBe("index-regen-failed:timeout");
        (await AssertRequestAsync(world.Db, world.Task.Id, request.RequestId, sourceSha, sourceFullRef)).State
            .ShouldNotBe(LandRequestState.NeedsResolution);
        (await world.Db.AgentTaskEvents.AsNoTracking().CountAsync(e => e.AgentTaskId == world.Task.Id
            && e.Type == AgentTaskEventType.Conflicted)).ShouldBe(0);
        (await world.Db.AgentTasks.AsNoTracking().CountAsync(t => t.Role == AgentTaskRole.Merge)).ShouldBe(0);
        (await RequiredGitAsync(world.Remote.Path, "rev-parse", "master")).Trim().ShouldBe(target);
    }

    private static async Task SeedIndexConflictAsync(World world)
    {
        await File.WriteAllTextAsync(Path.Combine(world.Task.WorktreePath!, DerivedImpactIndexRegen.RelativePath), "candidate-index\n");
        await RequiredGitAsync(world.Task.WorktreePath!, "add", DerivedImpactIndexRegen.RelativePath);
        await RequiredGitAsync(world.Task.WorktreePath!, "commit", "-m", "candidate index");
        await world.Repo.CommitFileAsync(DerivedImpactIndexRegen.RelativePath, "target-index\n");
        await world.Repo.GitAsync("push", "origin", "master");
    }

    // CARD-2706: a clean rebase whose landed change moves a builder input regenerates the index and lands it
    // as one commit on top, as the index-only conflict path does.
    [Test]
    public async Task Clean_rebase_that_adds_a_test_class_lands_the_regenerated_index()
    {
        var regenerator = new BuilderRegenerator();
        await using var world = await World.CreateAsync("clean", regenerator);
        await AddTestClassAsync(world);
        var (request, sourceSha, _, _, sourceFullRef) = await PublishAndRequestAsync(world.Land, world.Task);

        (await world.Land.RunAsync(world.Task.Id, null, CancellationToken.None)).ShouldBe(LandRunResult.Complete);

        regenerator.Calls.ShouldBe(1);
        var operation = await AssertBoundOperationAsync(world.Db, world.Task.Id, request.RequestId, sourceSha, sourceFullRef);
        operation.Publication.ShouldBe(LandPublicationOutcome.Landed);
        var sha = operation.RebasedSourceSha!;
        (await RequiredGitAsync(world.Remote.Path, "rev-parse", "master")).Trim().ShouldBe(sha);
        (await RequiredGitAsync(world.Remote.Path, "log", "-1", "--format=%s", sha)).Trim()
            .ShouldBe(DerivedImpactIndexRegen.CommitMessage);
        (await RequiredGitAsync(world.Remote.Path, "rev-parse", sha + "^")).Trim().ShouldBe(sourceSha);
        (await RequiredGitAsync(world.Remote.Path, "diff-tree", "--no-commit-id", "--name-only", "-r", sha)).Trim()
            .ShouldBe(DerivedImpactIndexRegen.RelativePath);
        var actual = await RequiredGitAsync(world.Remote.Path, "cat-file", "-p", sha + ":" + DerivedImpactIndexRegen.RelativePath);
        actual.ShouldNotBe("base-index\n");
        actual.ShouldBe(Encoding.UTF8.GetString(DerivedImpactIndexBuilder.Build(world.Repo.Path).Utf8));
    }

    [Test]
    public async Task Clean_rebase_regeneration_failure_refuses_and_publishes_nothing()
    {
        var regenerator = new FailingRegenerator();
        await using var world = await World.CreateAsync("clean-fail", regenerator);
        await AddTestClassAsync(world);
        var target = (await RequiredGitAsync(world.Remote.Path, "rev-parse", "master")).Trim();
        var (request, sourceSha, _, _, sourceFullRef) = await PublishAndRequestAsync(world.Land, world.Task);

        (await world.Land.RunAsync(world.Task.Id, null, CancellationToken.None)).ShouldBe(LandRunResult.Complete);

        regenerator.Calls.ShouldBe(1);
        var operation = await AssertBoundOperationAsync(world.Db, world.Task.Id, request.RequestId, sourceSha, sourceFullRef);
        operation.Phase.ShouldBe(LandPhase.Refused);
        operation.Publication.ShouldNotBe(LandPublicationOutcome.Landed);
        (await AssertRequestAsync(world.Db, world.Task.Id, request.RequestId, sourceSha, sourceFullRef)).State
            .ShouldBe(LandRequestState.NeedsResolution);
        var conflict = await world.Db.AgentTaskEvents.AsNoTracking().SingleAsync(e => e.AgentTaskId == world.Task.Id
            && e.Type == AgentTaskEventType.Conflicted);
        conflict.Detail.ShouldContain("index-regen-failed:nonzero");
        (await RequiredGitAsync(world.Remote.Path, "rev-parse", "master")).Trim().ShouldBe(target);
        // CARD-2723 A-4: the owner's status says what failed, not "Landing rebase conflicted.".
        (await world.Db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == world.Task.Id)).FailureReason
            .ShouldBe("Landing could not regenerate tests/derived-impact-index.json (index-regen-failed:nonzero).");
    }

    // The regeneration writes the index and builds its driver, so it runs beside the land worktree. There it would
    // rewrite files the incremental verification build compares by write time.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Regeneration_runs_in_the_rebase_worktree(bool conflict)
    {
        var regenerator = new BuilderRegenerator();
        await using var world = await World.CreateAsync("place", regenerator);
        await AddTestClassAsync(world);
        if (conflict)
        {
            await File.WriteAllTextAsync(Path.Combine(world.Task.WorktreePath!, DerivedImpactIndexRegen.RelativePath), "candidate-index\n");
            await RequiredGitAsync(world.Task.WorktreePath!, "commit", "-am", "candidate index");
            await world.Repo.CommitFileAsync(DerivedImpactIndexRegen.RelativePath, "target-index\n");
            await world.Repo.GitAsync("push", "origin", "master");
        }
        var (request, sourceSha, _, _, sourceFullRef) = await PublishAndRequestAsync(world.Land, world.Task);

        (await world.Land.RunAsync(world.Task.Id, null, CancellationToken.None)).ShouldBe(LandRunResult.Complete);

        var operation = await AssertBoundOperationAsync(world.Db, world.Task.Id, request.RequestId, sourceSha, sourceFullRef);
        operation.Publication.ShouldBe(LandPublicationOutcome.Landed);
        var worktree = regenerator.Worktrees.ShouldHaveSingleItem();
        Antiphon.Server.Infrastructure.Git.LandingGit.PathsEqual(worktree, ILandWorkspace.RebasePathFor(operation.LandWorktreePath!)).ShouldBeTrue(worktree);
        (await RequiredGitAsync(operation.LandWorktreePath!, "rev-parse", "HEAD")).Trim().ShouldBe(operation.RebasedSourceSha);
        (await RequiredGitAsync(operation.LandWorktreePath!, "log", "-1", "--format=%s")).Trim().ShouldBe(DerivedImpactIndexRegen.CommitMessage);
    }

    // CARD-2723 A-1: a clean land on a server without the SDK lands the reviewed commits without the regeneration
    // commit and records a Warning on the landing; it is never refused for ever.
    [Test]
    public async Task Clean_rebase_without_the_sdk_lands_unregenerated_with_a_warning()
    {
        var children = new NoSdkChildren();
        await using var world = await World.CreateAsync("clean-no-sdk", new DerivedImpactIndexRegenerator(null, children.RunAsync),
            seedDriver: true);
        await AddTestClassAsync(world);
        var (request, sourceSha, _, _, sourceFullRef) = await PublishAndRequestAsync(world.Land, world.Task);

        (await world.Land.RunAsync(world.Task.Id, null, CancellationToken.None)).ShouldBe(LandRunResult.Complete);

        var operation = await AssertBoundOperationAsync(world.Db, world.Task.Id, request.RequestId, sourceSha, sourceFullRef);
        operation.Publication.ShouldBe(LandPublicationOutcome.Landed);
        operation.RebasedSourceSha.ShouldBe(sourceSha);
        (await RequiredGitAsync(world.Remote.Path, "rev-parse", "master")).Trim().ShouldBe(sourceSha);
        (await RequiredGitAsync(world.Remote.Path, "show", sourceSha + ":tests/derived-impact-index.json")).ShouldBe("base-index\n");
        var warning = await world.Db.AgentTaskEvents.AsNoTracking().SingleAsync(e => e.AgentTaskId == world.Task.Id
            && e.Type == AgentTaskEventType.Warning && e.LandingOperationId == operation.Id);
        warning.Detail.ShouldContain("index-regen-unavailable:dotnet-sdk");
        warning.Detail.ShouldContain(DerivedImpactIndexRegen.RelativePath);
        warning.LandRequestId.ShouldBe(request.RequestId);
        (await world.Db.AgentTaskEvents.AsNoTracking().CountAsync(e => e.AgentTaskId == world.Task.Id
            && e.Type == AgentTaskEventType.Conflicted)).ShouldBe(0);
        children.Lines.ShouldBe(["dotnet --list-sdks"]);
    }

    // CARD-2723 D-1: a global.json the host cannot satisfy is not "no SDK". The real dotnet still lists its SDKs, so the
    // land builds the driver, the build fails, and the land refuses; it never lands unregenerated with a Warning.
    [Test]
    public async Task Clean_rebase_with_a_mismatched_global_json_on_an_sdk_host_refuses()
    {
        await using var world = await World.CreateAsync("clean-mismatch", new DerivedImpactIndexRegenerator(new GrantingSlots()),
            seedDriver: true, mismatchedGlobalJson: true);
        await AddTestClassAsync(world);
        var target = (await RequiredGitAsync(world.Remote.Path, "rev-parse", "master")).Trim();
        var (request, sourceSha, _, _, sourceFullRef) = await PublishAndRequestAsync(world.Land, world.Task);

        (await world.Land.RunAsync(world.Task.Id, null, CancellationToken.None)).ShouldBe(LandRunResult.Complete);

        var operation = await AssertBoundOperationAsync(world.Db, world.Task.Id, request.RequestId, sourceSha, sourceFullRef);
        operation.Phase.ShouldBe(LandPhase.Refused);
        operation.Publication.ShouldNotBe(LandPublicationOutcome.Landed);
        var conflict = await world.Db.AgentTaskEvents.AsNoTracking().SingleAsync(e => e.AgentTaskId == world.Task.Id
            && e.Type == AgentTaskEventType.Conflicted);
        conflict.Detail.ShouldContain("index-regen-failed:build-failed");
        (await world.Db.AgentTaskEvents.AsNoTracking().CountAsync(e => e.AgentTaskId == world.Task.Id
            && e.Type == AgentTaskEventType.Warning)).ShouldBe(0);
        (await RequiredGitAsync(world.Remote.Path, "rev-parse", "master")).Trim().ShouldBe(target);
    }

    // CARD-2723 A-4: a timed-out regeneration refuses the land without a Merge helper; a helper's regenerated index
    // would only send the next land into the same regeneration.
    [Test]
    public async Task Clean_rebase_regeneration_timeout_refuses_without_a_merge_helper()
    {
        var regenerator = new FailingRegenerator("timeout");
        await using var world = await World.CreateAsync("clean-timeout", regenerator);
        await AddTestClassAsync(world);
        var target = (await RequiredGitAsync(world.Remote.Path, "rev-parse", "master")).Trim();
        var (request, sourceSha, _, _, sourceFullRef) = await PublishAndRequestAsync(world.Land, world.Task);

        (await world.Land.RunAsync(world.Task.Id, null, CancellationToken.None)).ShouldBe(LandRunResult.Complete);

        regenerator.Calls.ShouldBe(1);
        var operation = await AssertBoundOperationAsync(world.Db, world.Task.Id, request.RequestId, sourceSha, sourceFullRef);
        operation.Phase.ShouldBe(LandPhase.Refused);
        operation.Publication.ShouldNotBe(LandPublicationOutcome.Landed);
        operation.LastReason.ShouldBe("index-regen-failed:timeout");
        (await AssertRequestAsync(world.Db, world.Task.Id, request.RequestId, sourceSha, sourceFullRef)).State
            .ShouldNotBe(LandRequestState.NeedsResolution);
        (await world.Db.AgentTaskEvents.AsNoTracking().CountAsync(e => e.AgentTaskId == world.Task.Id
            && e.Type == AgentTaskEventType.Conflicted)).ShouldBe(0);
        (await world.Db.AgentTasks.AsNoTracking().CountAsync(t => t.Role == AgentTaskRole.Merge)).ShouldBe(0);
        var refused = await world.Db.AgentTaskEvents.AsNoTracking().SingleAsync(e => e.AgentTaskId == world.Task.Id
            && e.Type == AgentTaskEventType.LandRefused);
        refused.Detail.ShouldContain("index-regen-failed:timeout");
        (await RequiredGitAsync(world.Remote.Path, "rev-parse", "master")).Trim().ShouldBe(target);
    }

    // A change that moves no builder input (a modified non-C# file) keeps today's clean path: no regeneration child.
    [Test]
    public async Task Clean_rebase_of_a_docs_edit_does_not_regenerate()
    {
        var regenerator = new BuilderRegenerator();
        await using var world = await World.CreateAsync("clean-docs", regenerator);
        await File.WriteAllTextAsync(Path.Combine(world.Task.WorktreePath!, "notes.md"), "edited\n");
        await RequiredGitAsync(world.Task.WorktreePath!, "commit", "-am", "edit notes");
        var (request, sourceSha, _, _, sourceFullRef) = await PublishAndRequestAsync(world.Land, world.Task);

        (await world.Land.RunAsync(world.Task.Id, null, CancellationToken.None)).ShouldBe(LandRunResult.Complete);

        regenerator.Calls.ShouldBe(0);
        var operation = await AssertBoundOperationAsync(world.Db, world.Task.Id, request.RequestId, sourceSha, sourceFullRef);
        operation.Publication.ShouldBe(LandPublicationOutcome.Landed);
        (await RequiredGitAsync(world.Remote.Path, "show", operation.RebasedSourceSha! + ":tests/derived-impact-index.json"))
            .ShouldBe("base-index\n");
    }

    private static async Task AddTestClassAsync(World world)
    {
        await File.WriteAllTextAsync(Path.Combine(world.Task.WorktreePath!, "tests", "AddedSampleTests.cs"),
            "namespace Fixture;\n\npublic class AddedSampleTests\n{\n    public void Holds()\n    {\n        new SampleTests();\n    }\n}\n");
        await RequiredGitAsync(world.Task.WorktreePath!, "add", "tests/AddedSampleTests.cs");
        await RequiredGitAsync(world.Task.WorktreePath!, "commit", "-m", "add a test class");
    }

    // CARD-2706: the land's staleness rule follows the builder's inputs; a walked source the rule missed would land stale.
    [Test]
    [Arguments("M", "tests/Antiphon.Tests/Application/NewTests.cs", true)]
    [Arguments("M", "server/Application/Services/X.cs", true)]
    [Arguments("M", "src/Antiphon.Build/Y.cs", true)]
    [Arguments("M", "tests/impacted-classes.json", true)]
    [Arguments("M", "tests/derived-impact-index.json", true)]
    [Arguments("M", "tests/derived-impact-index-known-os-gated.txt", true)]
    [Arguments("A", "docs/new-note.md", true)]
    [Arguments("D", "scripts/old.ps1", true)]
    [Arguments("T", "docs/link.md", true)]
    [Arguments("M", "docs/orchestration-loop.md", false)]
    [Arguments("M", "scripts/lib/Antiphon.Nightly/Z.cs", false)]
    [Arguments("M", "client/src/app.ts", false)]
    // CARD-2723 A-3: the driver's own inputs can change its output.
    [Arguments("M", "scripts/regenerate-derived-impact-index/Program.cs", true)]
    [Arguments("M", "scripts/regenerate-derived-impact-index/Antiphon.DerivedImpactIndex.csproj", true)]
    [Arguments("M", "tools/Antiphon.LandGraphAudit/ReleaseCompilerInputs.cs", true)]
    [Arguments("M", "Directory.Build.props", true)]
    [Arguments("M", "Directory.Build.targets", true)]
    [Arguments("M", "global.json", true)]
    [Arguments("M", "tests/Directory.Build.props", false)]
    [Arguments("M", "tools/Antiphon.LandGraphAudit/Other.cs", false)]
    public async Task Staleness_rule_follows_the_builder_inputs(string status, string path, bool stale)
    {
        DerivedImpactIndexRegen.MakesStale([(status, path)]).ShouldBe(stale);
        if (DerivedImpactIndexBuilder.IsWalkedSource(path))
            DerivedImpactIndexRegen.IsInput(path).ShouldBeTrue();
        DerivedImpactIndexRegen.IsInput(DerivedImpactIndexBuilder.OverrideRelativePath).ShouldBeTrue();
        await Task.CompletedTask;
    }

    // Unit 41 of docs/superpowers/plans/2026-11-22-remaining-ps1-to-csharp.md: the production regenerator probes only the
    // checkout's dotnet, builds the driver once at the slot's CPU grant, then runs the built driver itself once (CARD-2706:
    // no confirming second run), every child in the land worktree. No pwsh child and no regenerate-derived-impact-index.ps1.
    [Test]
    public async Task Regenerator_runs_the_built_driver_once()
    {
        using var land = new TemporaryDirectory("antiphon-ft5-argv");
        SeedDriverProject(land.Path);
        var children = new RecordingChildren("derived-impact windowsOnly count=1 linuxOnly count=0\nderived-impact-index changed\n",
            "derived-impact windowsOnly count=1 linuxOnly count=0\nderived-impact-index unchanged\n");
        var slots = new GrantingSlots();

        var result = await new DerivedImpactIndexRegenerator(slots, children.RunAsync).RegenerateAsync(land.Path, CancellationToken.None);

        (result.Succeeded, result.Changed, result.Reason, result.ToolchainUnavailable).ShouldBe((true, true, (string?)null, false));
        const string project = "scripts/regenerate-derived-impact-index/Antiphon.DerivedImpactIndex.csproj";
        var driver = "dotnet run --project " + project + " --no-build -p:UseAppHost=false -- " + Path.GetFullPath(land.Path);
        children.Lines.ShouldBe([
            "dotnet --list-sdks",
            "dotnet build " + project + " -p:UseAppHost=false --nologo -maxcpucount:2",
            driver,
        ]);
        children.Directories.ShouldAllBe(directory => directory == land.Path);
        (slots.Acquires, slots.Releases).ShouldBe((1, 1));
    }

    [Test]
    [Arguments("derived-impact windowsOnly count=1 linuxOnly count=0\n", "unexpected-output", 1)]
    public async Task Regenerator_refuses_a_driver_that_does_not_settle(string stdout, string reason, int runs)
    {
        using var land = new TemporaryDirectory("antiphon-ft5-settle");
        SeedDriverProject(land.Path);
        var children = new RecordingChildren(stdout);

        var result = await new DerivedImpactIndexRegenerator(new GrantingSlots(), children.RunAsync).RegenerateAsync(land.Path, CancellationToken.None);

        (result.Succeeded, result.Changed, result.Reason).ShouldBe((false, false, reason));
        children.Lines.Count(line => line.StartsWith("dotnet run ", StringComparison.Ordinal)).ShouldBe(runs);
    }

    // CARD-2723 A-1: a probe that did not answer does not prove the SDK absent, so it is a failure (refused), never
    // the unavailable toolchain that lets a clean land go ahead without the regeneration.
    [Test]
    public async Task Regenerator_probe_timeout_is_a_failure_not_an_unavailable_toolchain()
    {
        using var land = new TemporaryDirectory("antiphon-ft5-probe");
        SeedDriverProject(land.Path);
        var runs = 0;

        var result = await new DerivedImpactIndexRegenerator(new GrantingSlots(), (_, _, _, _) =>
        {
            runs++;
            throw new OperationCanceledException();
        }).RegenerateAsync(land.Path, CancellationToken.None);

        (result.Succeeded, result.Reason, result.ToolchainUnavailable).ShouldBe((false, "toolchain-check-timeout", false));
        runs.ShouldBe(1);
    }

    // CARD-2723 D-1: only an answered, empty `dotnet --list-sdks` is the unavailable toolchain; a non-zero exit (a host
    // that cannot answer) or a dotnet missing from PATH refuses as a failure, and neither starts a build.
    [Test]
    [Arguments("empty", "dotnet-sdk", true)]
    [Arguments("nonzero", "toolchain-check-failed", false)]
    [Arguments("missing", "toolchain-check-failed", false)]
    public async Task Regenerator_reports_no_sdk_only_for_an_empty_sdk_list(string probe, string reason, bool unavailable)
    {
        using var land = new TemporaryDirectory("antiphon-ft5-listsdks");
        SeedDriverProject(land.Path);
        var lines = new List<string>();

        var result = await new DerivedImpactIndexRegenerator(new GrantingSlots(), (_, file, args, _) =>
        {
            lines.Add(file + " " + string.Join(" ", args));
            return probe == "missing"
                ? throw new System.ComponentModel.Win32Exception(2)
                : Task.FromResult(new DerivedImpactRegenProcess(probe == "empty", ""));
        }).RegenerateAsync(land.Path, CancellationToken.None);

        (result.Succeeded, result.Reason, result.ToolchainUnavailable).ShouldBe((false, reason, unavailable));
        lines.ShouldBe(["dotnet --list-sdks"]);
    }

    [Test]
    public async Task Regenerator_without_the_driver_project_is_missing_generator()
    {
        using var land = new TemporaryDirectory("antiphon-ft5-nodriver");
        var children = new RecordingChildren("derived-impact-index unchanged\n");

        var result = await new DerivedImpactIndexRegenerator(new GrantingSlots(), children.RunAsync).RegenerateAsync(land.Path, CancellationToken.None);

        (result.Succeeded, result.Reason, result.ToolchainUnavailable).ShouldBe((false, "missing-generator", false));
        children.Lines.ShouldBeEmpty();
    }

    private static void SeedDriverProject(string land)
    {
        var project = Path.Combine(land, DerivedImpactIndexRegen.ProjectRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(project)!);
        File.WriteAllText(project, "<Project Sdk=\"Microsoft.NET.Sdk\" />\n");
    }

    // The children of one regeneration: each recorded as "<file> <argv>" with its directory; every child exits 0, and the
    // driver runs print the given outputs in turn (the last one repeats).
    private sealed class RecordingChildren(params string[] driverOutputs)
    {
        private int _runs;

        public List<string> Lines { get; } = [];

        public List<string> Directories { get; } = [];

        public Task<DerivedImpactRegenProcess> RunAsync(string cwd, string file, IReadOnlyList<string> args, CancellationToken ct)
        {
            Lines.Add(file + " " + string.Join(" ", args));
            Directories.Add(cwd);
            var stdout = args[0] == "run" ? driverOutputs[Math.Min(_runs++, driverOutputs.Length - 1)]
                : args[0] == "--list-sdks" ? "10.0.405 [/usr/share/dotnet/sdk]\n" : "";
            return Task.FromResult(new DerivedImpactRegenProcess(true, stdout));
        }
    }

    // A host whose dotnet answers `--list-sdks` with no SDK (the runtime-only server image). Any other child fails.
    private sealed class NoSdkChildren
    {
        public List<string> Lines { get; } = [];

        public Task<DerivedImpactRegenProcess> RunAsync(string cwd, string file, IReadOnlyList<string> args, CancellationToken ct)
        {
            Lines.Add(file + " " + string.Join(" ", args));
            return Task.FromResult(new DerivedImpactRegenProcess(args is ["--list-sdks"], ""));
        }
    }

    private sealed class GrantingSlots : IBuildSlotGate
    {
        public int Acquires { get; private set; }

        public int Releases { get; private set; }

        public Task<BuildSlotHold> AcquireAsync(string label, Action<string> report, CancellationToken ct)
        {
            Acquires++;
            return Task.FromResult(new BuildSlotHold(BuildSlotHoldOutcome.Granted, Guid.NewGuid(), 2, TimeSpan.Zero));
        }

        public Task ReleaseAsync(BuildSlotHold hold, Action<string> report, CancellationToken ct)
        {
            Releases++;
            return Task.CompletedTask;
        }
    }

    private sealed class BuilderRegenerator : IDerivedImpactIndexRegenerator
    {
        public int Calls { get; private set; }
        public List<string> Worktrees { get; } = [];

        public Task<DerivedImpactRegenResult> RegenerateAsync(string landWorktree, LandingVerifier.IndexObserver observer, CancellationToken ct)
        {
            Calls++;
            Worktrees.Add(landWorktree);
            var path = Path.Combine(landWorktree, DerivedImpactIndexRegen.RelativePath);
            var before = File.Exists(path) ? File.ReadAllBytes(path) : null;
            var index = DerivedImpactIndexBuilder.Build(landWorktree);
            DerivedImpactIndexBuilder.Write(landWorktree, index);
            var changed = before is null || !before.AsSpan().SequenceEqual(index.Utf8);
            return Task.FromResult(new DerivedImpactRegenResult(true, changed, null, 1));
        }
    }

    private sealed class FailingRegenerator(string reason = "nonzero") : IDerivedImpactIndexRegenerator
    {
        public int Calls { get; private set; }

        public Task<DerivedImpactRegenResult> RegenerateAsync(string landWorktree, LandingVerifier.IndexObserver observer, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new DerivedImpactRegenResult(false, false, reason, 1));
        }
    }

    private sealed class World : IAsyncDisposable
    {
        public ScratchGitRepo Repo { get; }
        public TemporaryDirectory Remote { get; }
        public AppDbContext Db { get; }
        public AgentTaskLandService Land { get; }
        public AgentTask Task { get; }
        private readonly IAsyncDisposable _schema;

        private World(ScratchGitRepo repo, TemporaryDirectory remote, AppDbContext db, AgentTaskLandService land,
            AgentTask task, IAsyncDisposable schema)
        {
            Repo = repo;
            Remote = remote;
            Db = db;
            Land = land;
            Task = task;
            _schema = schema;
        }

        public static async Task<World> CreateAsync(string name, IDerivedImpactIndexRegenerator regenerator,
            bool seedDriver = false, bool mismatchedGlobalJson = false)
        {
            var repo = new ScratchGitRepo("antiphon-ft5-" + name);
            var remote = new TemporaryDirectory("antiphon-ft5-" + name + "-remote");
            var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
            var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
            try
            {
                await ScratchGitRepo.GitInAsync(remote.Path, "init", "--bare");
                Directory.CreateDirectory(Path.Combine(repo.Path, "tests"));
                await repo.CommitFileAsync("tests/SampleTests.cs", SampleTests);
                await repo.CommitFileAsync(DerivedImpactIndexRegen.RelativePath, "base-index\n");
                await repo.CommitFileAsync("notes.md", "base\n");
                if (mismatchedGlobalJson)
                    await repo.CommitFileAsync("global.json", """{"sdk":{"version":"99.0.100","rollForward":"disable"}}""");
                if (seedDriver)
                {
                    Directory.CreateDirectory(Path.Combine(repo.Path, Path.GetDirectoryName(DerivedImpactIndexRegen.ProjectRelative)!));
                    await repo.CommitFileAsync(DerivedImpactIndexRegen.ProjectRelative, "<Project Sdk=\"Microsoft.NET.Sdk\" />\n");
                }
                await repo.GitAsync("remote", "add", "origin", remote.Path);
                await repo.GitAsync("push", "-u", "origin", "master");
                var (land, service) = CreateLand(db, repo, configureProtocol: protocol => protocol.IndexRegenerator = regenerator);
                var task = NewTask(repo.Path, mergeTarget: null);
                await service.CreateForTaskAsync(task, CancellationToken.None);
                task.Status = AgentTaskStatus.Succeeded;
                task.CompletedAt = DateTime.UtcNow;
                db.AgentTasks.Add(task);
                await db.SaveChangesAsync();
                return new World(repo, remote, db, land, task, schema);
            }
            catch
            {
                await db.DisposeAsync();
                await schema.DisposeAsync();
                remote.Dispose();
                repo.Dispose();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await _schema.DisposeAsync();
            Remote.Dispose();
            Repo.Dispose();
        }
    }
}
