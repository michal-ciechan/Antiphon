using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Services;

public sealed class PhoneHomeRunnerMirrorPublisher(ISessionRunnerDirectory runners) : IRunnerMirrorPublisher
{
    public Task<PhoneHomeWorkspacePublishResponse?> PublishAsync(
        AgentTask task, string baselineSha, string? remoteSha, CancellationToken ct) =>
        RequestAsync(task, RemoteWorkspaceService.OwnedBranch(task), baselineSha, remoteSha, seat: null, ct);

    // A deadline can fail without ever entering report settlement. Observe the owned ref
    // against the dispatch endpoint. A missing ref must never default to the baseline:
    // the runner would then say "equal" even though nothing was observed on origin.
    internal async Task<bool> IsCleanAtOriginAsync(AgentTask task, GhostSeatBinding seat, ITaskProgressGit git, CancellationToken ct)
    {
        var branch = RemoteWorkspaceService.OwnedBranch(task);
        var baseline = TaskProgressJson.TryReadBaseline(task.ProgressBaselineJson)?.Primary;
        if (branch is null || baseline?.OwnerTaskId != task.Id || baseline.FullRef != "refs/heads/" + branch
            || !GitObjectId.IsFull(baseline.LocalSha) || baseline.Remote?.EndpointFingerprint is not { Length: > 0 } fingerprint)
            return false;

        var origin = await git.ReadAdvertisedRefAsync(baseline.CanonicalRepository, baseline.FullRef, fingerprint, ct);
        if (origin.State != ProgressRemoteState.Present || !GitObjectId.IsFull(origin.Sha))
            return false;
        var mirror = await RequestAsync(task, branch, baseline.LocalSha, origin.Sha, seat, ct);
        return mirror is { Dirty: false, Relation: "equal", DescendsFromBaseline: true, Refusal: null, Pushed: false }
            && mirror.Seat == seat && mirror.Tip == origin.Sha;
    }

    private async Task<PhoneHomeWorkspacePublishResponse?> RequestAsync(
        AgentTask task, string? branch, string baselineSha, string? remoteSha, GhostSeatBinding? seat, CancellationToken ct)
    {
        if (branch is null || string.IsNullOrWhiteSpace(task.RunnerId) || string.IsNullOrWhiteSpace(task.RemoteWorktreePath))
            return null;
        var descriptor = await runners.DescribeAsync(task.RunnerId, ct);
        if (descriptor?.Capabilities?.Features?.Contains(RunnerCapabilityFeatures.WorkspacePublishV1) != true)
            return null;
        if (seat is not null && (descriptor is not { Available: true, DispatchEligible: true, Stale: false }
            || !descriptor.Capabilities.Features.Contains(RunnerCapabilityFeatures.GhostSeatReleaseV1)))
            return null;
        var cardBranch = DelegateBranchName.TryParse(branch, out var parsed) && parsed.CardNumber is not null;
        if (cardBranch
            && descriptor.Capabilities.Features.Contains(RunnerCapabilityFeatures.WorkspaceCardBranchV1, StringComparer.Ordinal) != true)
            return null;
        if (runners.Resolve(task.RunnerId) is not IPhoneHomeRunnerClient runner)
            return null;
        if (cardBranch
            && (await runner.GetCapabilitiesAsync(ct))?.Features?.Contains(RunnerCapabilityFeatures.WorkspaceCardBranchV1, StringComparer.Ordinal) != true)
            return null;
        return await runner.PublishWorkspaceAsync(new PhoneHomeWorkspacePublishRequest(
            task.RemoteWorktreePath, branch, baselineSha, remoteSha, Publish: seat is null, Seat: seat), ct);
    }
}
