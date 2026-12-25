using System.Globalization;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #159: who may manage and use a stored credential, and when it may make no call. A revoked or expired credential, a repo
/// outside <c>AllowedRepos</c>, a spend cap reached, or (with <c>OwnerRunsOnly</c>) a run its owner did not start fails new calls with
/// a reason that names the credential and never its value.
/// </summary>
public static class ReviewStoredCredentialRules
{
    public static string Label(ReviewStoredCredential credential) => $"Stored credential '{credential.Name}' ({credential.ProfileName})";

    /// <summary><c>active</c>, <c>expired</c> or <c>revoked</c>.</summary>
    public static string Status(ReviewStoredCredential credential, DateTime now) =>
        credential.RevokedAt is not null ? "revoked" : credential.ExpiresAt is { } expires && expires <= now ? "expired" : "active";

    /// <summary>The owner user, or a member of the owner team (<see cref="ReviewViewer.Teams"/>).</summary>
    public static bool Manages(ReviewStoredCredential credential, ReviewViewer viewer) =>
        credential.OwnerKind == ReviewStoredCredential.TeamOwner
            ? viewer.Teams.Contains(credential.Owner, StringComparer.OrdinalIgnoreCase)
            : string.Equals(credential.Owner, viewer.Login, StringComparison.OrdinalIgnoreCase);

    public static string? StateProblem(ReviewStoredCredential credential, DateTime now)
    {
        if (credential.RevokedAt is { } revoked)
            return string.Create(CultureInfo.InvariantCulture,
                $"{Label(credential)} was revoked at {revoked:yyyy-MM-dd HH:mm} UTC{(credential.RevokedBy is { } by ? $" by {by}" : "")}; no new model call is made under it.");
        if (credential.ExpiresAt is { } expires && expires <= now)
            return string.Create(CultureInfo.InvariantCulture, $"{Label(credential)} expired at {expires:yyyy-MM-dd HH:mm} UTC; no new model call is made under it.");
        return null;
    }

    public static bool AllowsRepo(ReviewStoredCredential credential, string repo) =>
        new ReviewCredentialProfileSettings { AllowedRepos = credential.AllowedRepos }.AllowsRepo(repo);

    /// <summary>With <c>OwnerRunsOnly</c>, why a run started by <paramref name="startedBy"/> (null: a trigger or policy) may not use it.</summary>
    public static string? OwnerRunsProblem(ReviewStoredCredential credential, string? startedBy) =>
        credential.OwnerRunsOnly && !string.Equals(startedBy, credential.Owner, StringComparison.OrdinalIgnoreCase)
            ? $"{Label(credential)} is used only for runs its owner '{credential.Owner}' starts; "
                + (startedBy is null ? "this run was started by a trigger." : $"this run was started by '{startedBy}'.")
            : null;

    /// <summary>Why a run of <paramref name="repo"/> started by <paramref name="startedBy"/> may make no call under it now, or null.</summary>
    public static string? StepProblem(ReviewStoredCredential credential, DateTime now, string? repo, string? startedBy)
    {
        if (StateProblem(credential, now) is { } state)
            return state;
        if (repo is not null && !AllowsRepo(credential, repo))
            return $"{Label(credential)} is not allowed for repo '{repo}' (its allowed repos: {string.Join(", ", credential.AllowedRepos)}).";
        return OwnerRunsProblem(credential, startedBy);
    }

    /// <summary>
    /// Why a new run may not select it: <see cref="StepProblem"/>, and when a person names it on the run (<paramref name="chooser"/>),
    /// that person must own it (or be in its team), or be an administrator choosing a credential not kept to its owner's runs.
    /// </summary>
    public static string? IntakeProblem(ReviewStoredCredential credential, DateTime now, string repo, string? startedBy, ReviewViewer? chooser,
        bool chooserIsAdmin)
    {
        if (StepProblem(credential, now, repo, startedBy) is { } problem)
            return problem;
        if (chooser is not null && !Manages(credential, chooser) && !chooserIsAdmin)
            return $"You may not use {Label(credential)}: it belongs to {credential.OwnerKind} '{credential.Owner}'.";
        return null;
    }

    public static string SpendCapProblem(ReviewStoredCredential credential, decimal spent, decimal cap)
    {
        var window = credential.SpendCapDays is { } d ? $" in the last {d} days" : "";
        var amounts = string.Create(CultureInfo.InvariantCulture, $"${spent:0.00} of ${cap:0.00}");
        return $"{Label(credential)} reached its spend cap: {amounts}{window}. No new model call is made under it (raise its spend cap in Credentials).";
    }
}
