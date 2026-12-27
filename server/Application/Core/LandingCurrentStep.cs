using Antiphon.Server.Application.Interfaces;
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
    /// <summary>The build itself runs with the lease released; under the lease the landing only prepares or skips it.</summary>
    public const string PreparingVerification = "preparing the verification build";
    public const string CheckingBeforePush = "last checks before the push";
    public const string Pushing = "pushing to the remote";
    public const string UpdatingMainCheckout = "updating the main checkout";
    public const string CleaningUp = "cleaning up the task worktree";

    public static LandingCurrentStep? Find(LandProgressRow? landing, DateTimeOffset leaseAcquiredAt)
    {
        if (landing is null)
            return null;
        // The database keeps microseconds; the in-process acquisition time is finer.
        var acquired = leaseAcquiredAt.UtcDateTime;
        acquired = acquired.AddTicks(-(acquired.Ticks % TimeSpan.TicksPerMicrosecond));
        LandingCurrentStep? Step(string name, DateTime? since) =>
            since is { } at && at >= acquired ? new(name, at) : null;

        // After publication the request may already be complete while the lease is still held.
        switch (landing.Phase)
        {
            // A resumed landing stamps its clean-up start before it finishes the main checkout, so only the phase
            // says that clean-up has begun.
            case LandPhase.PublicationConfirmed:
                return Step(UpdatingMainCheckout, landing.CanonicalAdvanceStartedAt);
            case LandPhase.CleanupStarted or LandPhase.Complete:
                return Step(CleaningUp, landing.CleanupStartedAt);
        }

        if (!landing.RequestRunning)
            return null;
        return landing.Phase switch
        {
            null => Step(Fetching, landing.LastAttemptAt),
            // A new attempt replaces the refused operation. Within one attempt (the target moved before the push)
            // the refusal is when fetching began again.
            LandPhase.Refused => Step(Fetching,
                landing.LastAttemptAt > landing.UpdatedAt ? landing.LastAttemptAt : landing.UpdatedAt),
            LandPhase.Inspected or LandPhase.RecoveryPinned => Step(PreparingWorktree, landing.CreatedAt),
            LandPhase.RebaseStarted => Step(Rebasing, landing.RebaseStartedAt),
            LandPhase.Prepared => Step(PreparingVerification, landing.PreparedAt)
                ?? Step(PreparingVerification, landing.VerificationStartedAt),
            LandPhase.Verified => Step(CheckingBeforePush, landing.VerifiedAt),
            LandPhase.PushStarted => Step(Pushing, landing.PushStartedAt),
            _ => null,
        };
    }
}
