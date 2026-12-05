using Antiphon.Server.Application.Services;
using Antiphon.Tests.TestHelpers;
using Antiphon.Tests.TestHelpers.Ports;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class LandingProtocolGuardUnitTests
{
    [Test]
    [Arguments("ambiguous")]
    [Arguments("locked")]
    [Arguments("prunable")]
    [Arguments("unrecorded")]
    [Arguments("valid")]
    public async Task C475_TargetRegistrationAuthority(string change)
    {
        using var git = new ControlledLandingGit();
        var op = new Antiphon.Server.Domain.Entities.AgentTaskLanding
        {
            Id = Guid.NewGuid(), TaskId = git.TaskId, Active = true,
            RepositoryPath = git.Repository, WorktreePath = git.Source,
            CommonDirectory = git.CommonDir, GitDirectory = git.GitDirectory,
            SourceFullRef = git.SourceRef, TargetFullRef = git.TargetRef,
            TargetBeforeSha = git.SeedSha, OriginalSourceSha = git.SeedSha,
            TargetCheckoutRecorded = change != "unrecorded",
            TargetCheckoutPath = change == "unrecorded" ? null : git.Repository,
        };
        if (change == "ambiguous") git.SetAmbiguousTargetRegistrations();
        if (change == "locked") git.SetTargetLocked();
        if (change == "prunable") git.SetTargetPrunable();
        var database = new InMemoryDatabase();
        var work = database.OpenUnitOfWork();
        var protocol = new AgentTaskLandingProtocol(null!, null!, work, new InMemoryRowLocks(work),
            git, null!, null!, null!, TimeProvider.System);
        // CARD-0688 D-5: the target decision now runs after publication, from HEAD files. A second checkout of
        // the target is a named residue (was ambiguous_target_checkout); registration lock/prune state and the
        // old "recorded" flag are no longer consulted (were target_registration_unavailable/target_checkout_changed).
        var method = typeof(AgentTaskLandingProtocol).GetMethod("CanonicalDecisionAsync",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var decision = (Task)method.Invoke(protocol, [op, CancellationToken.None])!;
        await decision;
        var (reason, checkout) = ((string?, string?))decision.GetType().GetProperty("Result")!.GetValue(decision)!;
        if (change == "ambiguous")
        {
            reason.ShouldBe("target_checked_out_elsewhere");
            checkout.ShouldBe(Path.Combine(git.Root, "canonical-alias"));
        }
        else
        {
            reason.ShouldBeNull();
            checkout.ShouldBe(git.Repository);
        }
        git.Trace.ShouldNotContain(a => a.Contains("--ff-only") || a[0] == "push");
    }
}
