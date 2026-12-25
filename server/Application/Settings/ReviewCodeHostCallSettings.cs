using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Settings;

/// <summary>
/// GitHub #324: <c>Review:CodeHostCalls</c>, how the review engine spends code-host calls. Read per use, so a database override applies
/// at once. The code host is slow (single-object GETs often take 3-7 s), so every avoidable call matters.
/// </summary>
public sealed class ReviewCodeHostCallSettings
{
    public const string SectionName = "Review:CodeHostCalls";

    /// <summary>
    /// Within one refresh, event or poll of a pull request, a GET repeated within this many seconds is answered from the first answer
    /// (the same pull request under its <c>/repositories/{id}</c> and <c>/repos/{owner}/{name}</c> forms included). Any write through
    /// the code host forgets them. 0 turns it off. Default 30.
    /// </summary>
    public int ReadScopeSeconds { get; set; } = 30;

    /// <summary>
    /// The code-host calls one refresh or event may make before work that can wait (the review-thread sync) is left to the next pass.
    /// Crossing it is logged once with the calls by endpoint. 0: no budget. Default 40.
    /// </summary>
    public int RefreshBudget { get; set; } = 40;

    /// <summary>
    /// Keep ETag-validated GET answers in the store (namespace <c>code-host</c>), so a restart revalidates with conditional requests
    /// (a <c>304</c>) instead of fetching everything again. Default on.
    /// </summary>
    public bool PersistResponses { get; set; } = true;

    /// <summary>
    /// After branch protection answers 403 or 404 for a repository (a token that is not an admin's, GitHub #306), how many hours its
    /// required checks are read only from the branch summary and the rulesets, without asking for the protection again. 0 asks every
    /// time. Default 24.
    /// </summary>
    public int ProtectionUnreadableHours { get; set; } = 24;

    /// <summary>
    /// GitHub #356: after a commit status write is refused (403 or 404) and the reviewer account's permission on the repository is below
    /// write (read or triage), how many hours status writes to that repository are skipped, with one line per round instead of a
    /// warning per write. 0 writes every time. Default 24.
    /// </summary>
    public int StatusRefusedHours { get; set; } = 24;

    /// <summary>
    /// A <c>pull_request</c> event produced at most this many seconds ago answers its own refresh's read of that pull request from its
    /// payload, with no API call. Older events (a backlog) read the pull request. 0 always reads. Default 120.
    /// </summary>
    public int PayloadSeconds { get; set; } = 120;

    /// <summary>The daily reconcile of tracked pull requests that events keep up to date.</summary>
    public ReviewPrReconcileSettings Reconcile { get; set; } = new();
}

/// <summary>
/// GitHub #324: <c>Review:CodeHostCalls:Reconcile</c>. Event-enrolled repositories are not polled, so a missed event would leave a run
/// behind forever. Once every <see cref="IntervalHours"/>, each tracked pull request is read again (a conditional request, so mostly a
/// <c>304</c>), compared with what Antiphon holds, and repaired as a poll would.
/// </summary>
public sealed class ReviewPrReconcileSettings
{
    /// <summary>Off: no daily reconcile. Default on.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Hours between passes, counted from the last pass's start (kept in the store across restarts). Default 24.</summary>
    public int IntervalHours { get; set; } = 24;

    /// <summary>Milliseconds between two pull requests, so the pass never bursts. Default 1000.</summary>
    public int PauseMs { get; set; } = 1000;

    /// <summary>The most pull requests one pass reads; the rest wait for the next pass. Default 500.</summary>
    public int MaxPullRequests { get; set; } = 500;

    /// <summary>Minutes after startup before the first pass when none was ever recorded. Default 10.</summary>
    public int FirstDelayMinutes { get; set; } = 10;
}

public sealed class ReviewCodeHostCallSettingsValidator : IValidateOptions<ReviewCodeHostCallSettings>
{
    public ValidateOptionsResult Validate(string? name, ReviewCodeHostCallSettings options)
    {
        var problems = new List<string>();
        void AtLeast(int value, int min, string key)
        {
            if (value < min)
                problems.Add($"{ReviewCodeHostCallSettings.SectionName}:{key} {value} is below {min}.");
        }

        AtLeast(options.ReadScopeSeconds, 0, nameof(options.ReadScopeSeconds));
        AtLeast(options.RefreshBudget, 0, nameof(options.RefreshBudget));
        AtLeast(options.ProtectionUnreadableHours, 0, nameof(options.ProtectionUnreadableHours));
        AtLeast(options.StatusRefusedHours, 0, nameof(options.StatusRefusedHours));
        AtLeast(options.PayloadSeconds, 0, nameof(options.PayloadSeconds));
        var reconcile = options.Reconcile ?? new ReviewPrReconcileSettings();
        AtLeast(reconcile.IntervalHours, 1, "Reconcile:IntervalHours");
        AtLeast(reconcile.PauseMs, 0, "Reconcile:PauseMs");
        AtLeast(reconcile.MaxPullRequests, 1, "Reconcile:MaxPullRequests");
        AtLeast(reconcile.FirstDelayMinutes, 0, "Reconcile:FirstDelayMinutes");
        return problems.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(problems);
    }
}
