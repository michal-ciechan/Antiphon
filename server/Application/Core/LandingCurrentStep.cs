using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-0743: what the landing that holds the repository mutation lease is doing, and since when. Read from the
/// step times the landing already saves on its request and operation; the landing itself records nothing for this.
/// A step counts only when it began under the current lease. A saved step of an earlier hold (a failed or cancelled
/// run, a server restart, the time before the verification window) is not evidence, so the step is then unknown.
/// </summary>
public sealed record LandingCurrentStep(string Name, DateTime Since)
{
    public const string Fetching = "fetching and checking the branches";
    public const string PreparingWorktree = "preparing the land worktree";
    public const string Rebasing = "rebasing onto the target";
    public const string Verifying = "verifying the commit to land";
    public const string CheckingBeforePush = "last checks before the push";
    public const string Pushing = "pushing to the remote";
    public const string UpdatingMainCheckout = "updating the main checkout";
    public const string CleaningUp = "cleaning up the task worktree";

    public static LandingCurrentStep? Find(
        AgentTaskLandRequest? request, AgentTaskLanding? landing, DateTimeOffset leaseAcquiredAt)
    {
        // The database keeps microseconds; the in-process acquisition time is finer.
        var acquired = leaseAcquiredAt.UtcDateTime;
        acquired = acquired.AddTicks(-(acquired.Ticks % TimeSpan.TicksPerMicrosecond));
        LandingCurrentStep? Step(string name, DateTime? since) =>
            since is { } at && at >= acquired ? new(name, at) : null;

        // Clean-up also covers the moments between the committed outcome and the release of the lease.
        if (landing?.Phase is LandPhase.PublicationConfirmed or LandPhase.CleanupStarted or LandPhase.Complete)
        {
            var updating = Step(UpdatingMainCheckout, landing.CanonicalAdvanceStartedAt);
            var cleaning = Step(CleaningUp, landing.CleanupStartedAt);
            return cleaning is null || updating?.Since > cleaning.Since ? updating : cleaning;
        }

        if (request is not { IsPending: true, State: LandRequestState.Running })
            return null;
        return landing?.Phase switch
        {
            null => Step(Fetching, request.LastAttemptAt),
            // A new attempt replaces the refused operation. Within one attempt (the target moved before the push)
            // the refusal is when fetching began again.
            LandPhase.Refused => Step(Fetching,
                request.LastAttemptAt > landing.UpdatedAt ? request.LastAttemptAt : landing.UpdatedAt),
            LandPhase.Inspected or LandPhase.RecoveryPinned => Step(PreparingWorktree, landing.CreatedAt),
            LandPhase.RebaseStarted => Step(Rebasing, landing.RebaseStartedAt),
            LandPhase.Prepared => Step(Verifying, landing.PreparedAt) ?? Step(Verifying, landing.VerificationStartedAt),
            LandPhase.Verified => Step(CheckingBeforePush, landing.VerifiedAt),
            LandPhase.PushStarted => Step(Pushing, landing.PushStartedAt),
            _ => null,
        };
    }
}
