using Antiphon.Server.Application.Review.Decisions;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// The reviewer agents (design 4.7) as one-shot <c>claude -p</c> calls on this server
/// (<c>Review:Agents:Transport</c> = <c>cli</c>), for an instance with no session runner. A first call
/// starts the reviewer in the background under a <c>cli:&lt;guid&gt;</c> handle and returns
/// <see cref="ReviewAgentStatus.Pending"/> at once; a poll with the handle stays Pending until it finishes,
/// then completes with the answer and its usage, or throws <see cref="ReviewAgentRunnerException"/> with
/// the reason. The run checks the head out as a detached worktree of the <c>Review:Agents:Repos</c> row's
/// <c>LocalPath</c> (a local-git subject's own path when there is no row, a GitHub repo's bare mirror
/// under <c>Review:Agents:MirrorRoot</c> when that is set), or runs in an empty folder with the pack
/// alone and says so. <c>claude</c> gets Read, Grep and Glob only, the group tier's model
/// (<c>Review:Agents:Cli:Models</c>), the brief with the pack always inline, and
/// <c>Review:Agents:TimeoutMinutes</c>. At most <c>Review:Agents:Cli:MaxParallel</c> run at once. Runs
/// live in memory: a handle from before a restart is reported lost, and Refresh reruns the review.
/// GitHub #120: the CLI is a profile (<see cref="ReviewCliProfiles"/>; <c>claude-code</c> by default), chosen per run,
/// reviewer group, repo row or instance (<see cref="ReviewAgentSettings.CliProfileFor"/>). A profile that cannot keep
/// the reviewer read-only is refused at the first call, before a checkout. The usage records the profile and its version.
/// GitHub #162: the reviewers of one run iteration share one working folder (<c>{root}/{run}-{iteration}</c>, cut once and
/// removed when the last of them ends), so the CLI's system prompt, which names the working directory, is the same for each of
/// them and the brief plus the pack's shared prefix stay one byte-identical, cacheable prompt prefix. With
/// <c>Review:Reviewers:PrefixWarmup</c> = <c>auto</c> the first reviewer per CLI profile and model starts alone and the others
/// follow its first output event (<see cref="ReviewReviewerSettings.PrefixWarmup"/>). The usage records the call's prompt-cache
/// read, write and uncached input tokens.
/// GitHub #162 follow-up: the provider's cache matches at block ends only, so Claude Code gets the shared prefix as appended system
/// text (<c>--append-system-prompt-file</c>, its own cached block) and only the group's part on stdin
/// (<see cref="ReviewReviewerSettings.PrefixAsSystemPrompt"/>); every call carries the cache affinity key a gateway can route on
/// (<see cref="ReviewReviewerSettings.CacheAffinity"/>, through <c>ANTHROPIC_CUSTOM_HEADERS</c>), and the usage records the first
/// turn's cache read and write and the prefix hit (<see cref="ReviewPrefixCacheUse"/>).
/// </summary>
public sealed class CliReviewAgentRunner : IReviewAgentRunner, IDisposable, IAsyncDisposable
{
    public const string HandlePrefix = "cli:";
    public const string Provider = "claude-cli";

    /// <summary>The reviewer's tools: read the checkout, nothing else.</summary>
    public static readonly IReadOnlyList<string> ReviewerTools = ["Read", "Grep", "Glob"];

    /// <summary>A finished run is kept this long for its poll, then forgotten.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromHours(6);

    private static readonly TimeSpan CleanupBudget = TimeSpan.FromMinutes(1);

    private readonly IClaudeCli _cli;
    private readonly IReviewCheckout _checkout;
    private readonly IOptions<ReviewAgentSettings> _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<CliReviewAgentRunner> _logger;
    private readonly ReviewReviewerSlots _slots;
    private readonly CancellationTokenSource _stopping = new();
    private readonly ConcurrentDictionary<string, Run> _runs = new(StringComparer.Ordinal);

    /// <summary>GitHub #270: per shared session, the totals its last call reported and when, so a resumed call records only its own share.</summary>
    private readonly ConcurrentDictionary<string, (ClaudeCliResult Totals, DateTimeOffset At)> _sessions = new(StringComparer.Ordinal);

    /// <summary>GitHub #342: per fork base session id, the base call (once) and when it last touched the prompt cache.</summary>
    private readonly ConcurrentDictionary<string, ForkBase> _forkBases = new(StringComparer.Ordinal);
    private readonly string _root;
    private readonly IReviewArtifactStore? _artifacts;
    private readonly IOptions<ReviewTracePropagationSettings>? _propagation;
    private readonly bool _excludePullRequestText;
    private readonly IOptions<ReviewSettings>? _review;
    private readonly IOptions<ReviewReviewerSettings>? _reviewers;
    private readonly Dictionary<string, SharedFolder> _folders = new(StringComparer.OrdinalIgnoreCase);
    private readonly ReviewPrefixWarmups _warmups;
    private readonly Lazy<string?> _defaultConfigDirectory;
    private static readonly DiagnosticsRedactor Redactor = new(includePaths: true);

    /// <summary>GitHub #330: where each answer is saved as soon as it is in; null keeps answers in memory only.</summary>
    private readonly IReviewAgentAnswerStore? _answers;

    /// <summary>CARD-2316: handles this server no longer held in memory whose saved answer a stop returned, and when (each once).</summary>
    private readonly ConcurrentDictionary<string, DateTimeOffset> _recoveredStops = new(StringComparer.Ordinal);

    /// <param name="propagation">GitHub #129: <c>Review:Trace:Propagation</c>; null (or off) launches without trace variables.</param>
    /// <param name="review">GitHub #152: the <c>Review:Providers</c> price tables; null (or no row) keeps the CLI's own cost figure.</param>
    /// <param name="reviewers">GitHub #162: <c>Review:Reviewers</c> for the prefix warm-up; null is its default (<c>auto</c>).</param>
    public CliReviewAgentRunner(IClaudeCli cli, IReviewCheckout checkout, IOptions<ReviewAgentSettings> settings, TimeProvider time,
        ILogger<CliReviewAgentRunner> logger, string? workRoot = null, IReviewArtifactStore? artifacts = null,
        IOptions<ReviewTracePropagationSettings>? propagation = null, IOptions<ReviewArtifactSettings>? artifactSettings = null,
        IOptions<ReviewSettings>? review = null, IOptions<ReviewReviewerSettings>? reviewers = null,
        IOptions<ReviewEvalBudgetSettings>? evals = null, IReviewAgentAnswerStore? answers = null)
    {
        _answers = answers;
        _review = review;
        _reviewers = reviewers;
        _cli = cli;
        _checkout = checkout;
        _settings = settings;
        _time = time;
        _logger = logger;
        _artifacts = artifacts;
        _propagation = propagation;
        _excludePullRequestText = artifactSettings?.Value.ExcludePullRequestText == true;
        // CARD-2524: live reviewers take a free slot first; eval reviewers hold at most Review:Evals:MaxParallel of them.
        _slots = new ReviewReviewerSlots(settings.Value.Cli.MaxParallel, (evals?.Value ?? new ReviewEvalBudgetSettings()).MaxParallel);
        _root = string.IsNullOrWhiteSpace(workRoot) ? Path.Combine(Path.GetTempPath(), "antiphon-review-cli") : workRoot;
        _warmups = new ReviewPrefixWarmups(reviewers, time, logger);
        _defaultConfigDirectory = new Lazy<string?>(DefaultConfigDirectory);
    }

    /// <summary>CARD-2316: the handle a first launch runs under, minted now so the walk commits it before the call starts.</summary>
    public string? ReserveHandle(ReviewAgentRequest request) => HandlePrefix + Guid.NewGuid().ToString("N");

    /// <summary>
    /// GitHub #368: the head made reachable in the repository the reviewers check out (the repo row's path, a local subject's, or the
    /// server mirror, created when missing); null when there is no such repository (the reviewers then read the pack only).
    /// </summary>
    public Task<string?> TryReachHeadAsync(ReviewAgentRequest probe, CancellationToken ct)
    {
        var options = _settings.Value;
        if (RepoPath(probe, options) is not { } repoPath)
            return Task.FromResult<string?>(null);
        var remote = probe.Host == ReviewHost.GitHub
            ? new ReviewCheckoutRemote(probe.Repo, CreateMirror: repoPath == MirrorPath(options.MirrorRoot, probe.Repo))
            : null;
        return _checkout.TryReachHeadAsync(repoPath, remote, probe.Host == ReviewHost.GitHub ? probe.PrNumber : null, probe.HeadSha, ct);
    }

    /// <summary>CARD-2316: <paramref name="request"/>'s reservation when it is one of this runner's handles; else null.</summary>
    private static string? Reserved(ReviewAgentRequest request) =>
        request.ReservedHandle is { Length: > 0 } reserved && reserved.StartsWith(HandlePrefix, StringComparison.Ordinal) ? reserved : null;

    public Task<ReviewAgentResult> RunAsync(ReviewAgentRequest request, CancellationToken ct)
    {
        Forget();
        if (request.Handle is { Length: > 0 } handle)
            return PollAsync(request, handle, ct);
        // CARD-2316: a launch under a reservation already running here (its walk lost the acknowledgement) polls that call.
        var reserved = Reserved(request);
        if (reserved is not null && _runs.ContainsKey(reserved))
            return PollAsync(request, reserved, ct);

        // GitHub #120: an unknown profile, or one that cannot keep the reviewer read-only, is refused here, before a
        // checkout or a process: the node fails with the reason.
        var (name, source) = _settings.Value.CliProfileFor(request.CliProfile, request.SettingsGroupKey, request.Repo, request.ModelProfile);
        ReviewCliProfile profile;
        try
        {
            profile = ReviewCliProfiles.RequireReadOnly(name);
        }
        catch (CliProfileRefusedException ex)
        {
            throw new ReviewAgentRunnerException($"Reviewer {request.GroupKey} was not started ({source} CLI profile): {ex.Message}");
        }

        var id = Guid.NewGuid().ToString("N");
        // GitHub #143: a tier the profile has no row for takes the nearest more capable tier's row, and the log says so.
        var model = _settings.Value.CliModelFor(profile, request.Tier);
        var key = reserved ?? HandlePrefix + id;
        var run = new Run(model.Value) { Handle = key };
        if (!_runs.TryAdd(key, run))
            return PollAsync(request, key, ct);
        // GitHub #342: a fork session's base call is its chain's warm-up, so forks never wait on the prefix warm-up as well.
        var (lead, follow) = request.Session is { Fork: true } && profile.Name == ReviewCliProfiles.ClaudeCodeName
            ? (null, null)
            : JoinWarmup(request, profile, model.Value);
        run.Lead = lead;
        // GitHub #279: a call stopped before its model call starts is abandoned; the server's own stop abandons every call.
        run.Abandon = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
        run.Work = Task.Run(() => ExecuteAsync(request, profile, run, follow, run.Abandon.Token), CancellationToken.None);
        _logger.LogInformation("Review run {RunId} reviewer {Group}: started {Cli} ({Model}, {Source} profile {Profile}, tier {Tier}{Fallback}) as {Handle} at {HeadSha}",
            request.RunId, request.GroupKey, profile.Label, model.Value, source, profile.Name, request.Tier,
            model.FallbackNote is { } note ? $", fell back {note}" : "", key, request.HeadSha);
        return Task.FromResult(ReviewAgentResult.Pending(key));
    }

    /// <summary>The run behind <paramref name="handle"/>, for tests that wait on it; null when unknown.</summary>
    public Task? Completion(string handle) => _runs.TryGetValue(handle, out var run) ? run.Work : null;

    public sealed record Activity(ReviewNodeStatus Status, DateTime? StartedAt, string Model, long InputTokens, long OutputTokens);

    public Activity? GetActivity(string handle)
    {
        if (!_runs.TryGetValue(handle, out var run))
            return null;

        lock (run)
        {
            var status = run.FinishedAt is not null ? ReviewNodeStatus.Waiting
                : run.StartedAt is not null ? ReviewNodeStatus.Running : ReviewNodeStatus.Pending;
            return new Activity(status, run.StartedAt, run.Usage?.Model ?? run.LiveUsage.Model ?? run.Model,
                run.Usage?.InputTokens ?? run.LiveUsage.InputTokens, run.Usage?.OutputTokens ?? run.LiveUsage.OutputTokens);
        }
    }

    /// <summary>Stops every running reviewer (their process trees are killed). The source is not disposed: runs still read its token.</summary>
    public void Dispose() => _stopping.Cancel();

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();
        try
        {
            await Task.WhenAll(_runs.Values.Select(run => run.Work ?? Task.CompletedTask))
                .WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (TimeoutException) { }
    }

    private async Task<ReviewAgentResult> PollAsync(ReviewAgentRequest request, string handle, CancellationToken ct)
    {
        if (!_runs.TryGetValue(handle, out var run))
        {
            // CARD-2316: a call whose saved answer a stop returned is retired like any stopped call: it never completes a poll.
            if (_recoveredStops.ContainsKey(handle))
                return ReviewAgentResult.Pending(handle);
            // GitHub #330: an answer saved before a restart is used, so the reviewer is not run (and paid for) again.
            if (await RecoverAsync(request, handle, ct) is { } recovered)
                return recovered;
            throw new ReviewAgentRunnerException(
                $"Reviewer run {handle} for group {request.GroupKey} is not known to this server: it was lost (most likely in a server restart, " +
                "or the reviewer transport changed). Refresh the run to rerun the review.") { Lost = true };
        }

        lock (run)
        {
            // GitHub #279: a stopped call's usage went to its retired execution; its walk is superseded and never takes the result.
            if (run.FinishedAt is null || run.Stopped)
                return ReviewAgentResult.Pending(handle);
            if (run.Error is { } error)
                throw new ReviewAgentRunnerException(error);
            // GitHub #279: the walk records this usage, so a later stop returns none.
            run.Taken = true;
            // GitHub #164: a capped call completes with its partial text and the cap.
            return ReviewAgentResult.Completed(run.Text ?? "", run.Usage) with { Cap = run.Cap };
        }
    }

    /// <summary>
    /// GitHub #279: a push superseded the round. A call whose model call is running is stopped like a capped one, so the usage its
    /// stream reported is priced and returned; one that finished before anyone polled it returns its usage; one that has not started
    /// its model call is abandoned and returns null. Each handle is stopped once.
    /// </summary>
    public async Task<ReviewAgentUsage?> StopAsync(string handle, CancellationToken ct)
    {
        if (!_runs.TryGetValue(handle, out var run))
            return null;
        CancellationTokenSource? stop, abandon;
        lock (run)
        {
            // CARD-2316: a taken call is still open (so unbilled) when its receipt never committed; its usage is returned once.
            if (run.Stopped)
                return null;
            run.Stopped = true;
            if (run.FinishedAt is not null)
                return run.Usage;
            run.CapLimit ??= ReviewCallLimits.Superseded;
            (stop, abandon) = (run.CapStop, run.Abandon);
        }

        try
        {
            if (stop is null)
            {
                // Not yet in its model call (waiting for a slot, the warm-up or the checkout): nothing was spent.
                if (abandon is not null)
                    await abandon.CancelAsync();
                return null;
            }

            await stop.CancelAsync();
        }
        catch (ObjectDisposedException)
        {
            // The call ended meanwhile: its own usage is returned below.
        }

        try
        {
            await run.Finished.Task.WaitAsync(StopWait, ct);
        }
        catch (TimeoutException)
        {
            _logger.LogWarning("Reviewer {Handle} did not stop within {Seconds} s of its round being superseded; its usage is not recorded",
                handle, StopWait.TotalSeconds);
        }
        lock (run)
            return run.FinishedAt is not null ? run.Usage : null;
    }

    /// <summary>
    /// CARD-2316: stops the call behind <paramref name="handle"/>, an open reviewer item of run <paramref name="runId"/>. A call this
    /// server no longer holds (a restart) returns the usage of the answer saved for that run, once; an unknown call returns null.
    /// </summary>
    public Task<ReviewAgentUsage?> StopAsync(Guid runId, string handle, CancellationToken ct) =>
        _runs.ContainsKey(handle) ? StopAsync(handle, ct) : StopRecoveredAsync(runId, handle, ct);

    private async Task<ReviewAgentUsage?> StopRecoveredAsync(Guid runId, string handle, CancellationToken ct)
    {
        if (_answers is null || !handle.StartsWith(HandlePrefix, StringComparison.Ordinal) || !_recoveredStops.TryAdd(handle, _time.GetUtcNow()))
            return null;
        ReviewAgentAnswer? saved = null;
        try
        {
            saved = await _answers.FindAsync(handle, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("Review run {RunId}: the saved answer of stopped reviewer {Handle} could not be read ({ErrorType}: {Error}); its usage is "
                + "not recorded", runId, handle, ex.GetType().Name, ex.Message);
        }

        if (saved is null || saved.RunId != runId)
        {
            _recoveredStops.TryRemove(handle, out _);
            return null;
        }

        return JsonSerializer.Deserialize<ReviewAgentUsage>(saved.UsageJson, AnswerJson);
    }

    /// <summary>GitHub #279: how long a superseded call is given to stop and report its usage.</summary>
    internal static TimeSpan StopWait { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// GitHub #164: <c>Review:Reviewers:Limits</c> for one reviewer call, by its tier, model, chain and group (the defaults when the
    /// section is not registered).
    /// </summary>
    internal ReviewCallLimits LimitsFor(ReviewAgentRequest request, string model) =>
        (_reviewers?.Value.Limits ?? new ReviewReviewerLimitSettings()).For(request.Tier, model, request.Chain, request.SettingsGroupKey);

    /// <summary>
    /// GitHub #164: stops the call at the first cap its running totals reach: input tokens, cost priced from the price table, and
    /// (for a profile whose CLI has no turn flag) turns. Claude Code enforces its own <c>--max-turns</c> and <c>--max-budget-usd</c>.
    /// Called under the run's lock after each stream event.
    /// </summary>
    private void CheckCaps(Run run, ReviewCliProfile profile)
    {
        if (run.Caps is not { } caps || run.CapStop is not { } stop || run.CapLimit is not null)
            return;
        string? limit = null;
        if (caps.MaxTurns is { } turns && profile.Name != ReviewCliProfiles.ClaudeCodeName && run.LiveUsage.Turns > turns)
            limit = ReviewCallLimits.Turns;
        else if (caps.MaxInputTokens is { } input && run.LiveUsage.InputTokens > input)
            limit = ReviewCallLimits.InputTokens;
        else if (caps.MaxCostUsd is { } budget && _review?.Value.Providers is { Count: > 0 } providers
                 && ReviewModelPricing.Price(providers, profile, run.Model, run.LiveUsage.Snapshot(run.Model), _settings.Value.Cli.PriceMultiplier)
                     is { Source: ReviewModelPricing.PriceTable or ReviewModelPricing.Mixed, CostUsd: var cost } && cost > budget)
            limit = ReviewCallLimits.CostUsd;
        if (limit is null)
            return;
        run.CapLimit = limit;
        // Not inline: the kill must not run on the thread that is reading the stream.
        _ = stop.CancelAsync();
    }

    private async Task ExecuteAsync(ReviewAgentRequest request, ReviewCliProfile profile, Run run, ReviewPrefixWarmups.Gate? follow,
        CancellationToken stopping)
    {
        var options = _settings.Value;
        var model = run.Model;
        var call = string.IsNullOrWhiteSpace(model) ? profile.Label : $"{profile.Label} {model}";
        // The default profile's request stays exactly what it was before GitHub #120 (no profile name on it).
        var requested = profile.Name == ReviewCliProfiles.ClaudeCodeName ? null : profile.Name;
        var timeout = TimeSpan.FromMinutes(Math.Max(1, options.TimeoutMinutes));
        IDisposable? slot = null;
        try
        {
            if (follow is not null)
                await _warmups.FollowAsync(request, follow, stopping);
            slot = await _slots.WaitAsync(request.SlotKind, stopping);
            lock (run)
                run.StartedAt = _time.GetUtcNow().UtcDateTime;
            // GitHub #162: one folder per run iteration, shared by its reviewers, so the working directory in the CLI's system
            // prompt is the same for each of them.
            var directory = FolderFor(request);
            var repoPath = RepoPath(request, options);
            var remote = request.Host == ReviewHost.GitHub
                ? new ReviewCheckoutRemote(request.Repo, CreateMirror: repoPath is not null && repoPath == MirrorPath(options.MirrorRoot, request.Repo))
                : null;
            await AcquireFolderAsync(directory, repoPath, ct => _checkout.AddAsync(repoPath!, remote,
                request.Host == ReviewHost.GitHub ? request.PrNumber : null, request.HeadSha, directory, ct), stopping,
                ct => ReviewPackageFolders.AddAsync(_checkout, options, request, directory, _logger, ct));

            string? systemFile = null;
            try
            {
                var (prompt, _, packStart) = DelegationReviewAgentRunner.FormatBrief(request, options,
                    inlineLimit: int.MaxValue, hasCheckout: repoPath is not null);
                // GitHub #162 follow-up: the provider's prompt cache matches at block ends, not at any byte prefix, and the CLI sends the
                // prompt as one user block, so a shared prefix inside it is never read by the next reviewer. Claude Code gets the shared
                // prefix as appended system text (its own cached block) and only the group's part on stdin.
                var sharedEnd = ReviewPromptPrefix.SharedEnd(request, prompt, packStart) ?? 0;
                var shared = prompt[..sharedEnd];
                run.Lead?.SetPrefixChars(shared.Length);
                if (profile.Name == ReviewCliProfiles.ClaudeCodeName && (_reviewers?.Value.SharedPrefixAsSystem ?? true)
                    && sharedEnd > 0 && sharedEnd < prompt.Length)
                    systemFile = await WriteSystemPromptAsync(request, shared, stopping);
                var stdin = systemFile is null ? prompt : prompt[sharedEnd..];
                // GitHub #270: a shared reviewer session (claude-code only). The first group keeps the session; a later one resumes it and sends
                // only its own part of the pack, after a short preface: the brief, the pack and the files it read are already in context. The
                // same shared prefix goes as system text again, so the whole conversation so far is read from the prompt cache.
                var session = profile.Name == ReviewCliProfiles.ClaudeCodeName ? request.Session : null;
                if (session is { Resume: true, Fork: false })
                    stdin = ReviewReviewerSessions.FollowUpPreface + (sharedEnd > 0 && sharedEnd < prompt.Length ? prompt[sharedEnd..] : prompt);
                // GitHub #162 follow-up: the cache affinity key a load-balancing gateway can route on (ANTHROPIC_CUSTOM_HEADERS).
                var affinity = ReviewPromptPrefix.AffinityHeader(_reviewers?.Value, request, shared);
                var headers = affinity is { } header
                    ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [header.Key] = header.Value }
                    : null;
                // GitHub #129: TRACEPARENT (and Claude Code's own trace export) only with Review:Trace:Propagation on.
                var environment = ReviewTracePropagation.ForReviewer(_propagation?.Value, request.RunId, request.NodeExecutionId,
                    claudeCode: profile.Name == ReviewCliProfiles.ClaudeCodeName);
                // CARD-2522 (GitHub #292): a shared session needs a config directory Claude Code can keep the session in.
                if (session is not null && SessionConfigDirectory() is { } configDirectory)
                    environment = new Dictionary<string, string?>(environment ?? new Dictionary<string, string?>(), StringComparer.Ordinal)
                    {
                        [ReviewReviewerSessions.ConfigDirectoryVariable] = configDirectory,
                    };
                // GitHub #164: the per-call caps. The CLI's own flags where it has them, else the running totals of the stream
                // (CheckCaps) and a wall-clock timer stop the call through ClaudeCliRequest.Stop, as cleanly as the timeout does.
                var caps = LimitsFor(request, model);
                using var capStop = new CancellationTokenSource();
                lock (run)
                {
                    run.Caps = caps;
                    run.CapStop = capStop;
                }

                if (caps.MaxMinutes is { } maxMinutes && TimeSpan.FromMinutes(maxMinutes) < timeout)
                    capStop.CancelAfter(TimeSpan.FromMinutes(maxMinutes));

                // GitHub #342: a fork session. The chain's base call (once per runner) loads the shared prefix and the pack, then this group
                // continues from it in a session of its own with only its own part, so it reads the pack from the prompt cache.
                ClaudeCliResult? baseTotals = null;
                ClaudeCliResult? baseRan = null;
                if (session is { Fork: true })
                {
                    if (sharedEnd <= 0 || sharedEnd >= prompt.Length)
                        throw new ReviewAgentRunnerException($"Reviewer {request.GroupKey}: the brief has no shared prefix to fork a base session from");
                    var baseCall = new ClaudeCliRequest(
                        systemFile is null ? shared + "\n\n" + ReviewReviewerSessions.ForkBasePrompt : ReviewReviewerSessions.ForkBasePrompt,
                        model, ReviewerTools, directory, timeout, requested)
                    {
                        LaunchEnvironment = environment, AppendSystemPromptFile = systemFile, CustomHeaders = headers, SessionId = session.Id,
                    };
                    (baseTotals, baseRan) = await ForkBaseAsync(request, session.Id, baseCall, stopping);
                    stdin = ReviewReviewerSessions.ForkPreface + prompt[sharedEnd..];
                }

                var callStarted = Stopwatch.GetTimestamp();
                ClaudeCliResult answer;
                string? capLimit = null;
                var estimated = false;
                try
                {
                    answer = await CallAsync(request, new(stdin, model, ReviewerTools, directory, timeout, requested)
                    {
                        LaunchEnvironment = environment, MaxTurns = caps.MaxTurns, MaxBudgetUsd = caps.MaxCostUsd, Stop = capStop.Token,
                        AppendSystemPromptFile = systemFile, CustomHeaders = headers,
                        SessionId = session?.Id, ResumeSession = session?.Resume == true, ForkSession = session?.Fork == true,
                    }, prompt, systemFile is null ? null : shared, packStart!.Value, profile, run, stopping);
                    capLimit = answer.CapReason;
                    if (session is { Fork: true })
                    {
                        // GitHub #342: only this fork's own usage, never the base's again (the base's totals are the earlier report).
                        long streamed;
                        lock (run)
                            streamed = run.LiveUsage.InputTokens;
                        answer = ReviewReviewerSessions.ThisCall(answer, baseTotals, streamed);
                    }
                    else if (session is not null)
                    {
                        // GitHub #270: what this call added, should the CLI report the session's totals so far on a resume.
                        var reported = answer with { Text = "" };
                        if (session.Resume)
                        {
                            long streamed;
                            lock (run)
                                streamed = run.LiveUsage.InputTokens;
                            answer = ReviewReviewerSessions.ThisCall(answer,
                                _sessions.TryGetValue(session.Id, out var earlier) ? earlier.Totals : null, streamed);
                        }
                        _sessions[session.Id] = (reported, _time.GetUtcNow());
                    }
                }
                catch (ClaudeCliException ex) when (ex.Kind == ClaudeCliFailureKind.Capped)
                {
                    // Stopped on the stream's totals or the timer: what the stream reported is the call's usage.
                    lock (run)
                    {
                        capLimit = run.CapLimit ?? ReviewCallLimits.Minutes;
                        // GitHub #279: a superseded call also counts the request it had in flight, estimated.
                        var inFlight = capLimit == ReviewCallLimits.Superseded && run.LiveUsage.InFlight is not null;
                        answer = run.LiveUsage.Snapshot(model, withInFlight: inFlight) with { CliName = profile.Name };
                        estimated = inFlight;
                    }

                    // GitHub #279: stopped before the stream reported a turn, the prompt was still sent: estimate it from its length.
                    if (capLimit == ReviewCallLimits.Superseded && answer.InputTokens == 0 && answer.OutputTokens == 0)
                    {
                        var guess = EstimatedTokens(prompt.Length);
                        answer = answer with
                        {
                            InputTokens = guess,
                            Models = [new ClaudeCliModelUsage(answer.Model, guess, 0, 0, 0)],
                        };
                        estimated = true;
                    }
                }

                // GitHub #152: a Review:Providers price row overrides the CLI's own figure (wrong for a gateway model the CLI does
                // not know, wrong for a Claude model whenever the CLI's built-in table differs from the gateway's, absent for Codex);
                // the usage records which one it is and which table priced it.
                var cost = ReviewModelPricing.Price(_review?.Value.Providers, profile, model, answer, options.Cli.PriceMultiplier);
                // GitHub #392: a model the price table has no row for (a CLI upgrade moved an alias to a new model) is priced by the
                // CLI's own figure: said here, and named on the call and the run.
                if (cost.Unpriced is { } unpricedModels)
                    _logger.LogWarning("Review run {RunId} reviewer {Group}: {Cli} {Model}: the price table has no row for {Unpriced}, priced by the CLI's figure",
                        request.RunId, request.GroupKey, profile.Label, answer.Model, unpricedModels);
                // GitHub #157: a credential profile's key makes the call metered, whatever the server's own environment says.
                var credentialEnvironment = ReviewCredentialEnvironment.ForCurrent(profile);
                var basis = ClaudeCliCostBasis.Resolve(options.Cli.CostBasis,
                    name => credentialEnvironment.TryGetValue(name, out var value) ? value : Environment.GetEnvironmentVariable(name));
                var promptCache = PromptCache(answer);
                if (capLimit is not null)
                {
                    int turns;
                    lock (run)
                        turns = run.LiveUsage.Turns;
                    var cap = new ReviewCallCap(capLimit, caps.Reached(capLimit))
                    {
                        Turns = answer.Turns ?? (turns > 0 ? (int?)turns : null),
                        InputTokens = answer.InputTokens,
                        CostUsd = cost.CostUsd,
                        Minutes = Math.Round(Stopwatch.GetElapsedTime(callStarted).TotalMinutes, 2),
                    };
                    lock (run)
                        run.Cap = cap;
                    if (capLimit == ReviewCallLimits.Superseded)
                        _logger.LogInformation("Review run {RunId} reviewer {Group}: {Cli} {Model} was stopped: a push superseded the round; its usage so far is kept",
                            request.RunId, request.GroupKey, profile.Label, answer.Model);
                    else
                        _logger.LogWarning("Review run {RunId} reviewer {Group}: {Cli} {Model} was capped: {Cap}; its partial output is kept",
                            request.RunId, request.GroupKey, profile.Label, answer.Model, cap.Describe());
                }

                // GitHub #342: the chain's base call (or refresh turn) this call ran first, priced the same way; the fan-out charges it.
                ReviewAgentUsage BaseUsage(ClaudeCliResult ran)
                {
                    var price = ReviewModelPricing.Price(_review?.Value.Providers, profile, model, ran, options.Cli.PriceMultiplier);
                    var cache = PromptCache(ran);
                    return new ReviewAgentUsage(profile.Provider, ran.Model, ReviewTransport.OneShot, ran.InputTokens, ran.OutputTokens, price.CostUsd,
                        basis, ran.CliName, ran.CliVersion, price.Source)
                    {
                        CostTable = price.Table, CredentialFingerprint = ran.CredentialFingerprint, UnpricedModels = price.Unpriced,
                        CacheReadTokens = cache?.Read, CacheWriteTokens = cache?.Write, UncachedInputTokens = cache?.Uncached,
                    };
                }

                // GitHub #201: the call's agent turns and tool calls (by tool), as its stream reported them; the CLI's own turn count
                // (a capped Claude Code result's num_turns) wins when it gave one.
                int? callTurns, callTools;
                IReadOnlyDictionary<string, int>? toolNames;
                ReviewPrefixCacheUse? prefixCache;
                lock (run)
                {
                    var counted = run.LiveUsage.Turns > 0 || run.LiveUsage.ToolCalls > 0;
                    callTurns = answer.Turns ?? (counted ? run.LiveUsage.Turns : null);
                    callTools = counted || answer.Turns is not null ? run.LiveUsage.ToolCalls : null;
                    toolNames = run.LiveUsage.ToolCalls > 0 ? new Dictionary<string, int>(run.LiveUsage.Tools, StringComparer.Ordinal) : null;
                    // GitHub #162 follow-up: the first turn against the prompt cache, and how much of the shared prefix it read.
                    prefixCache = run.LiveUsage.FirstTurn is { } first
                        ? ReviewPrefixCacheUse.Measure(first.Read, first.Write, first.Uncached, shared.Length, prompt.Length - shared.Length)
                        : null;
                }

                Finish(run, answer.Text, new ReviewAgentUsage(profile.Provider, answer.Model, ReviewTransport.OneShot, answer.InputTokens,
                    answer.OutputTokens, cost.CostUsd, basis, answer.CliName, answer.CliVersion,
                    estimated ? ReviewModelPricing.Estimate : cost.Source)
                {
                    CostTable = estimated ? null : cost.Table,
                    UnpricedModels = estimated ? null : cost.Unpriced,
                    CredentialFingerprint = answer.CredentialFingerprint,
                    CacheReadTokens = promptCache?.Read, CacheWriteTokens = promptCache?.Write, UncachedInputTokens = promptCache?.Uncached,
                    Turns = callTurns, ToolCalls = callTools, Tools = toolNames, PrefixCache = prefixCache,
                    ForkBase = baseRan is null ? null : BaseUsage(baseRan),
                }, null);
                _logger.LogInformation("Review run {RunId} reviewer {Group}: {Cli} {Model} answered ({InputTokens} in, {OutputTokens} out, prompt cache {CacheRead} read, {CacheWrite} written, {Uncached} uncached; prefix hit {PrefixHit} of {PrefixTokens} tokens on the first turn ({FirstRead} read, {FirstWrite} written); ${Cost} from {CostSource}, CLI reported ${CliCost}; {CliName} {CliVersion})",
                    request.RunId, request.GroupKey, profile.Label, answer.Model, answer.InputTokens, answer.OutputTokens, promptCache?.Read,
                    promptCache?.Write, promptCache?.Uncached, prefixCache?.PrefixHitTokens, prefixCache?.PrefixTokens, prefixCache?.FirstTurnCacheRead,
                    prefixCache?.FirstTurnCacheWrite, cost.CostUsd, cost.Source, answer.CostUsd, answer.CliName, answer.CliVersion);
                // GitHub #330: saved before the call's transcripts and records are written (after this call ends), so a restart from here
                // on does not run the reviewer again.
                await SaveAnswerAsync(request, run);
            }
            finally
            {
                if (systemFile is not null)
                    TryDeleteFile(systemFile);
                await ReleaseFolderAsync(directory, repoPath);
            }
        }
        catch (ClaudeCliException ex) when (ex.TimedOut)
        {
            Fail(run, request, $"Reviewer {request.GroupKey} ({call}) did not finish within {timeout.TotalMinutes:0} minutes " +
                "(Review:Agents:TimeoutMinutes); it was stopped.");
        }
        catch (ClaudeCliException ex)
        {
            Fail(run, request, $"Reviewer {request.GroupKey} ({call}) failed: {ex.Message}");
        }
        catch (ReviewAgentRunnerException ex)
        {
            Fail(run, request, ex.Message);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            Fail(run, request, _stopping.IsCancellationRequested
                ? $"Reviewer {request.GroupKey} was stopped because the server is shutting down; Refresh the run to rerun it."
                : $"Reviewer {request.GroupKey} was not started: a push superseded the round.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Review run {RunId} reviewer {Group}: the one-shot reviewer could not run", request.RunId, request.GroupKey);
            Fail(run, request, $"Reviewer {request.GroupKey} ({call}) could not run: {ex.Message}");
        }
        finally
        {
            // GitHub #162: a first reviewer that ends (or fails) before any output lets the others start.
            run.Lead?.End();
            slot?.Dispose();
            // GitHub #330: an answered call's transcripts and records, written once its answer is saved and its slot is free.
            await RecordAsync(run, request);
        }
    }

    /// <summary>GitHub #330: saves a finished call's answer (text, usage, cap) under its handle; a failure to save is logged, not fatal.</summary>
    private async Task SaveAnswerAsync(ReviewAgentRequest request, Run run)
    {
        if (_answers is null)
            return;
        ReviewAgentAnswer answer;
        lock (run)
        {
            if (run.Error is not null || run.Text is null)
                return;
            answer = new ReviewAgentAnswer
            {
                Handle = run.Handle, RunId = request.RunId, NodeExecutionId = request.NodeExecutionId, GroupKey = request.GroupKey,
                Text = run.Text, UsageJson = JsonSerializer.Serialize(run.Usage, AnswerJson),
                CapJson = run.Cap is null ? null : JsonSerializer.Serialize(run.Cap, AnswerJson),
                CreatedAt = _time.GetUtcNow().UtcDateTime,
            };
        }

        try
        {
            await _answers.SaveAsync(answer, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Review run {RunId} reviewer {Group}: the answer of {Handle} could not be saved ({ErrorType}: {Error}); a restart "
                + "before the walk takes it runs the reviewer again", request.RunId, request.GroupKey, run.Handle, ex.GetType().Name, ex.Message);
        }
    }

    /// <summary>GitHub #330: the answer saved under <paramref name="handle"/> for this run, as a completed (or capped) result; else null.</summary>
    private async Task<ReviewAgentResult?> RecoverAsync(ReviewAgentRequest request, string handle, CancellationToken ct)
    {
        if (_answers is null)
            return null;
        ReviewAgentAnswer? saved;
        try
        {
            saved = await _answers.FindAsync(handle, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("Review run {RunId} reviewer {Group}: the saved answer of {Handle} could not be read ({ErrorType}: {Error})",
                request.RunId, request.GroupKey, handle, ex.GetType().Name, ex.Message);
            return null;
        }

        if (saved is null || saved.RunId != request.RunId)
            return null;
        var usage = JsonSerializer.Deserialize<ReviewAgentUsage>(saved.UsageJson, AnswerJson);
        var cap = saved.CapJson is null ? null : JsonSerializer.Deserialize<ReviewCallCap>(saved.CapJson, AnswerJson);
        _logger.LogInformation("Review run {RunId} reviewer {Group}: {Handle} answered before a server restart; its saved answer is used, so the "
            + "reviewer is not run again", request.RunId, request.GroupKey, handle);
        return ReviewAgentResult.Completed(saved.Text, usage) with { Cap = cap, Recovered = true };
    }

    private static readonly JsonSerializerOptions AnswerJson = new(JsonSerializerDefaults.Web);

    /// <summary>GitHub #330: writes the call's deferred transcripts and records, once; a failure is logged.</summary>
    private async Task RecordAsync(Run run, ReviewAgentRequest request)
    {
        Func<Task>? record;
        lock (run)
        {
            record = run.Record;
            run.Record = null;
        }

        if (record is null)
            return;
        try
        {
            await record();
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Review run {RunId} reviewer {Group}: the call's transcripts and records could not be written ({ErrorType}: {Error})",
                request.RunId, request.GroupKey, ex.GetType().Name, ex.Message);
        }
    }

    /// <summary>GitHub #279: input tokens estimated from a prompt's length (about four characters a token).</summary>
    internal static long EstimatedTokens(int promptChars) => Math.Max(1, (promptChars + 3) / 4);

    /// <summary>GitHub #162: the prompt cache's part in a call, summed over its models; null when the CLI reported no token split.</summary>
    internal static (long Read, long Write, long Uncached)? PromptCache(ClaudeCliResult answer) =>
        answer.Models is { Count: > 0 } models
            ? (models.Sum(m => m.CacheReadTokens), models.Sum(m => m.CacheWriteTokens), models.Sum(m => m.InputTokens))
            : null;

    /// <summary>
    /// CARD-2522: the Claude Code config directory for a shared-session call (<see cref="ReviewReviewerSessions.ConfigDirectory"/>), made
    /// if missing; null keeps the CLI's own. The default directory's check runs once per runner; a directory that cannot be made is
    /// logged and left out, so the call runs as before (and a failed resume falls back as before).
    /// </summary>
    internal string? SessionConfigDirectory()
    {
        var configured = _reviewers?.Value.SessionConfigDirectory;
        var directory = string.IsNullOrWhiteSpace(configured) ? _defaultConfigDirectory.Value : configured.Trim();
        if (directory is null)
            return null;
        try
        {
            Directory.CreateDirectory(directory);
            return directory;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            _logger.LogWarning("Shared reviewer session: the Claude Code config directory {Directory} could not be made ({Reason}); the CLI keeps its own",
                directory, ex.Message);
            return null;
        }
    }

    private string? DefaultConfigDirectory()
    {
        var directory = ReviewReviewerSessions.ConfigDirectory(null, _root, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetEnvironmentVariable, CanWrite, File.Exists);
        if (directory is not null)
            _logger.LogInformation("Shared reviewer session: the Claude Code config directory cannot be written, so shared-session calls keep their session in {Directory}",
                directory);
        return directory;
    }

    /// <summary>CARD-2522: whether a file can be made in <paramref name="directory"/> (a probe file, removed at once).</summary>
    internal static bool CanWrite(string directory)
    {
        try
        {
            using var probe = new FileStream(Path.Combine(directory, $".antiphon-write-probe-{Guid.NewGuid():N}"), FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 1, FileOptions.DeleteOnClose);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>
    /// GitHub #162: the working folder every reviewer of the request's run iteration shares. CARD-2842: "own" keeps clear of the
    /// folders of older servers, which have no record of their maker and would be refused.
    /// </summary>
    internal string FolderFor(ReviewAgentRequest request) => Path.Combine(_root, $"{request.RunId:N}-{request.Iteration}-own");

    /// <summary>
    /// GitHub #162 follow-up: writes the shared prefix (UTF-8, no byte order mark) to a file of its own under the work root, outside every
    /// reviewer's working folder, for <c>--append-system-prompt-file</c>: one per run iteration, reviewer group and attempt
    /// (<c>system-prompts/&lt;run&gt;-&lt;iteration&gt;-&lt;group&gt;-a&lt;attempt&gt;.md</c>), so a call's argv names it the same way each time.
    /// The CLI reads its text, so the path is not part of the prompt.
    /// </summary>
    private async Task<string> WriteSystemPromptAsync(ReviewAgentRequest request, string text, CancellationToken ct)
    {
        var folder = Path.Combine(_root, "system-prompts");
        Directory.CreateDirectory(folder);
        var safe = new string(request.GroupKey.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').Take(40).ToArray());
        var group = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(request.GroupKey)))[..8];
        var file = Path.Combine(folder, $"{request.RunId:N}-{request.Iteration}-{safe}-{group}-a{request.Attempt}.md");
        await File.WriteAllTextAsync(file, text, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false), ct);
        return file;
    }

    private static void TryDeleteFile(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// GitHub #162: the first prefix warm-up per run iteration, CLI profile and model leads; a later reviewer of the same key follows
    /// it. Both are null with <c>Review:Reviewers:PrefixWarmup</c> = <c>off</c>.
    /// </summary>
    /// <summary>
    /// GitHub #342: the fork base session <paramref name="id"/>. The first fork of a chain runs <paramref name="call"/> (the base call) while
    /// the others wait, so no fork starts before the base's cache write is complete. A base older than
    /// <c>Review:Reviewers:ForkMaxBaseAgeSeconds</c> gets one cheap throwaway fork first, which reads the pack back from the prompt cache and
    /// so keeps it there. Returns the base's reported totals (what a fork's report may still include) and the call this fork ran for the
    /// chain (the base or the refresh), else null. A base that failed fails every fork of it, each of which then runs on its own.
    /// </summary>
    private async Task<(ClaudeCliResult Totals, ClaudeCliResult? Ran)> ForkBaseAsync(ReviewAgentRequest request, string id, ClaudeCliRequest call,
        CancellationToken ct)
    {
        var entry = _forkBases.GetOrAdd(id, _ => new ForkBase { At = _time.GetUtcNow() });
        await entry.Gate.WaitAsync(ct);
        try
        {
            if (entry.Failure is { } failure)
                throw new ReviewAgentRunnerException($"Reviewer {request.GroupKey}: fork base session {id} failed: {failure}");
            if (entry.Totals is null)
            {
                ClaudeCliResult started;
                try
                {
                    started = await _cli.RunAsync(call, ct);
                }
                catch (ClaudeCliException ex)
                {
                    (entry.Failure, entry.At) = (ex.Message, _time.GetUtcNow());
                    throw new ReviewAgentRunnerException($"Reviewer {request.GroupKey}: fork base session {id} failed: {ex.Message}");
                }

                (entry.Totals, entry.At) = (started with { Text = "" }, _time.GetUtcNow());
                var cache = PromptCache(started);
                _logger.LogInformation("Review run {RunId}: fork base session {Session} started by reviewer {Group} ({Model}; prompt cache {CacheWrite} "
                    + "written, {CacheRead} read, {Uncached} uncached; ${Cost} from the CLI)", request.RunId, id, request.GroupKey, started.Model,
                    cache?.Write, cache?.Read, cache?.Uncached, started.CostUsd);
                return (entry.Totals, started);
            }

            var maxAge = _reviewers?.Value.ForkMaxBaseAgeSeconds ?? new ReviewReviewerSettings().ForkMaxBaseAgeSeconds;
            var age = _time.GetUtcNow() - entry.At;
            if (maxAge <= 0 || age <= TimeSpan.FromSeconds(maxAge))
                return (entry.Totals, null);
            try
            {
                var refreshed = await _cli.RunAsync(call with
                {
                    Prompt = ReviewReviewerSessions.ForkBaseRefreshPrompt, ResumeSession = true, ForkSession = true,
                }, ct);
                entry.At = _time.GetUtcNow();
                _logger.LogInformation("Review run {RunId}: fork base session {Session} was {Age:0} s old, so reviewer {Group} refreshed it first",
                    request.RunId, id, age.TotalSeconds, request.GroupKey);
                return (entry.Totals, refreshed);
            }
            catch (ClaudeCliException ex)
            {
                // The fork still runs: it reads the base if the cache still holds it, else writes the pack again (the fan-out flags it).
                _logger.LogWarning("Review run {RunId}: refreshing fork base session {Session} for reviewer {Group} failed ({Reason})",
                    request.RunId, id, request.GroupKey, ex.Message);
                return (entry.Totals, null);
            }
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    private (ReviewPrefixWarmups.Gate? Lead, ReviewPrefixWarmups.Gate? Follow) JoinWarmup(ReviewAgentRequest request, ReviewCliProfile profile,
        string model) =>
        _warmups.Join($"{request.RunId:N}/{request.Iteration}/{profile.Name}/{model}");

    /// <summary>
    /// GitHub #162: joins the shared folder <paramref name="directory"/>, cutting it first when no reviewer holds it (the checkout, or
    /// an empty folder without a repo; a folder left behind by a lost run is removed first). Reviewers only read, so they share it.
    /// </summary>
    private async Task AcquireFolderAsync(string directory, string? repoPath, Func<CancellationToken, Task> add, CancellationToken ct,
        Func<CancellationToken, Task<IReadOnlyList<(string RepoPath, string Directory)>>>? packages = null)
    {
        SharedFolder folder;
        lock (_folders)
        {
            if (!_folders.TryGetValue(directory, out folder!))
                _folders[directory] = folder = new SharedFolder();
            folder.References++;
        }

        var joined = false;
        try
        {
            await folder.Gate.WaitAsync(ct);
            try
            {
                if (folder.Users == 0)
                {
                    if (Directory.Exists(directory))
                        await RemoveFolderAsync(directory, repoPath, folder);
                    try
                    {
                        if (repoPath is not null)
                            await add(ct);
                        else
                            Directory.CreateDirectory(directory);
                        // GitHub #232: the first-party package sources the packs offered, read-only beside the reviewed code.
                        folder.Packages = packages is null ? [] : await packages(ct);
                    }
                    catch
                    {
                        await RemoveFolderAsync(directory, repoPath, folder);
                        throw;
                    }
                }

                folder.Users++;
                joined = true;
            }
            finally
            {
                folder.Gate.Release();
            }
        }
        finally
        {
            if (!joined)
                Unreference(directory, folder);
        }
    }

    /// <summary>GitHub #162: leaves the shared folder; the last reviewer to leave removes it.</summary>
    private async Task ReleaseFolderAsync(string directory, string? repoPath)
    {
        SharedFolder? folder;
        lock (_folders)
            _folders.TryGetValue(directory, out folder);
        if (folder is null)
            return;
        await folder.Gate.WaitAsync(CancellationToken.None);
        try
        {
            if (--folder.Users == 0)
                await RemoveFolderAsync(directory, repoPath, folder);
        }
        finally
        {
            folder.Gate.Release();
            Unreference(directory, folder);
        }
    }

    private void Unreference(string directory, SharedFolder folder)
    {
        lock (_folders)
        {
            if (--folder.References == 0)
                _folders.Remove(directory);
        }
    }

    private async Task RemoveFolderAsync(string directory, string? repoPath, SharedFolder folder)
    {
        using var cleanup = new CancellationTokenSource(CleanupBudget);
        await ReviewPackageFolders.RemoveAsync(_checkout, folder.Packages, cleanup.Token);
        folder.Packages = [];
        if (repoPath is not null)
            await _checkout.RemoveAsync(repoPath, directory, cleanup.Token);
        else if (Path.Combine(directory, ReviewPackageSources.FolderRoot) is var kept
            && (!Directory.Exists(kept) || !Directory.EnumerateDirectories(kept).Any()))
            TryDelete(directory);
    }

    /// <param name="prompt">The whole brief (the prompt artifact and its spans); <see cref="ClaudeCliRequest.Prompt"/> is its part on stdin.</param>
    /// <param name="appendedSystem">GitHub #162 follow-up: the shared prefix sent as appended system text, kept on the call record; else null.</param>
    private async Task<ClaudeCliResult> CallAsync(ReviewAgentRequest request, ClaudeCliRequest call, string prompt, string? appendedSystem, int packStart,
        ReviewCliProfile profile, Run run, CancellationToken ct)
    {
        call = call with
        {
            CaptureEventLineAsync = line =>
            {
                bool output;
                lock (run)
                {
                    run.LiveUsage.Capture(line);
                    output = run.LiveUsage.HasOutput;
                    // GitHub #164: a running total past its cap stops the call.
                    CheckCaps(run, profile);
                }

                if (output)
                    run.Lead?.FirstOutput(request);
                return Task.CompletedTask;
            },
        };
        var artifactLocation = request.ArtifactLocation;
        if (artifactLocation is null && request.NodeExecutionId is { } id && request.NodeStartedAt is { } date)
            artifactLocation = new(request.RunId, id, request.Iteration, date);
        if (_artifacts is not { Enabled: true } || artifactLocation is not { } location)
            return await _cli.RunAsync(call, ct);

        int lastRetained;
        try
        {
            lastRetained = (await _artifacts.ListAsync(location, ct)).Select(part => part.Attempt).DefaultIfEmpty().Max();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("Could not list artifacts for review execution {ExecutionId}: {ErrorType}",
                location.ExecutionId, ex.GetType().Name);
            return await _cli.RunAsync(call, ct);
        }
        var attempt = Math.Max(request.Attempt, lastRetained + 1);
        await ReviewPromptArtifacts.WriteAsync(_artifacts, location, attempt, prompt,
            PromptSpans(request, prompt, packStart), _excludePullRequestText, null, ct);
        var transcript = _excludePullRequestText ? null : new ReviewCliTranscript(_artifacts, location, attempt, _time);
        ReviewCliTranscript? native = null;
        using var snapshotStop = new CancellationTokenSource();
        var snapshots = transcript?.PublishPartialAsync(snapshotStop.Token) ?? Task.CompletedTask;
        var start = Stopwatch.GetTimestamp();
        ClaudeCliRawOutput? raw = null;
        ClaudeCliResult? answer = null;
        string? error = null;
        string? init = null;
        var startedAt = _time.GetUtcNow().UtcDateTime;
        var timedOut = false;
        var capped = false;
        try
        {
            answer = await _cli.RunAsync(call with
            {
                CaptureOutput = output => raw = output,
                CaptureNativeEventLineAsync = _excludePullRequestText ? null : (id, line) =>
                {
                    native ??= new ReviewCliTranscript(_artifacts, location, attempt, _time,
                        ReviewArtifactParts.NativeTranscript, nativeConversationId: id.ToString("D"), publishFirst: false);
                    return native.CaptureAsync(line);
                },
                CaptureEventLineAsync = async line =>
                {
                    // GitHub #171: the CLI's system/init event is part of the request its call record keeps.
                    if (init is null && Decisions.ReviewModelCallRecords.IsCliInit(line))
                        init = line;
                    await call.CaptureEventLineAsync!(line);
                    if (transcript is not null) await transcript.CaptureAsync(line);
                },
            }, ct);
            return answer;
        }
        catch (ClaudeCliException ex)
        {
            error = ex.Message;
            timedOut = ex.TimedOut;
            capped = ex.Kind == ClaudeCliFailureKind.Capped;
            throw;
        }
        finally
        {
            await snapshotStop.CancelAsync();
            await snapshots;
            // GitHub #164: a call stopped at a per-call cap (by the CLI or by us) is "capped".
            var status = answer?.CapReason is not null || capped ? "capped"
                : answer is not null ? "completed" : timedOut ? "timed_out" : ct.IsCancellationRequested ? "cancelled" : "failed";
            var elapsed = Stopwatch.GetElapsedTime(start);

            // GitHub #330: the transcripts, the output and the call record (the whole prompt and the CLI's output, redacted) are the heavy
            // part. An answered call writes them after its answer is saved (CliReviewAgentRunner.RecordAsync); any other call writes them now.
            async Task WriteRecordsAsync()
            {
                if (transcript is not null) await transcript.FinishAsync(status, CancellationToken.None);
                if (native is not null)
                    await native.FinishAsync(status, CancellationToken.None);
                var metadata = $"Provider: {profile.Provider}\nTransport: OneShot\nModel: {answer?.Model ?? call.Model}\n" +
                    $"CLI: {profile.Name} {answer?.CliVersion}\nDuration: {elapsed.TotalMilliseconds:F0} ms\n" +
                    $"Exit code: {raw?.ExitCode}\nTokens: {answer?.InputTokens} in, {answer?.OutputTokens} out\n" +
                    (answer is not null && PromptCache(answer) is { } promptCache
                        ? $"Prompt cache: {promptCache.Read} read, {promptCache.Write} written, {promptCache.Uncached} uncached\n"
                        : "") +
                    $"Reported cost USD: {answer?.CostUsd}\nStatus: {status}";
                var text = _excludePullRequestText ? metadata : $"{metadata}\nError: {error}\n\nStderr:\n{raw?.Stderr}\n\nParsed answer:\n{answer?.Text}";
                await _artifacts.WriteAsync(location, attempt, _excludePullRequestText ? ReviewArtifactParts.OutputMetadata : "output", Redactor.Redact(text), CancellationToken.None);
                await ReviewModelCallArtifacts.RecordRetainedAsync(_artifacts, location, attempt, _excludePullRequestText,
                    "reviewer", profile.Provider, "OneShot", answer?.Model ?? call.Model, status);
                // GitHub #171: the one-shot reviewer call's own record: the prompt with the CLI's init event, its result event, usage split.
                var record = new ReviewModelCallCapture
                {
                    CallId = Guid.NewGuid(), Input = call.Prompt, CliOutput = raw, CliInitEvent = init, CliVersion = answer?.CliVersion,
                    AppendSystemPrompt = appendedSystem,
                };
                var usage = answer is null ? null : new DecisionUsage(answer.InputTokens, answer.OutputTokens)
                {
                    CacheReadTokens = answer.Models?.Sum(m => m.CacheReadTokens) ?? 0,
                    CacheWriteTokens = answer.Models?.Sum(m => m.CacheWriteTokens) ?? 0,
                };
                await Decisions.ReviewModelCallRecords.WriteAsync(_artifacts, location, attempt, _excludePullRequestText, record,
                    new Decisions.ReviewModelCallRecordInput(record.CallId, attempt - 1, "reviewer", profile.Provider, "OneShot", call.Model,
                        null, null, startedAt, elapsed, status,
                        answer is null || usage is null ? null : new CompletionResult(answer.Text, usage, answer.CostUsd, "cli-reported",
                            new DecisionServedBy(profile.Provider, "OneShot", answer.Model))
                        {
                            // GitHub #152 follow-up: the record keeps the CLI's own figure, so it names the CLI table that priced it.
                            CostSource = profile.ReportsCost ? ReviewModelPricing.Cli : ReviewModelPricing.Unpriced,
                            CostTable = profile.ReportsCost ? ReviewModelPricing.CliTable(answer.CliName ?? profile.Name, answer.CliVersion) : null,
                        },
                        error, null, null));
            }

            if (answer is null)
                await WriteRecordsAsync();
            else
                lock (run)
                    run.Record = WriteRecordsAsync;
        }
    }

    internal static IReadOnlyList<ReviewPromptSpan> PromptSpans(ReviewAgentRequest request, string prompt, int? packStart)
    {
        if (packStart is not { } start)
            return [new("brief-template", 0, prompt.Length)];

        var pack = request.Pack.TrimEnd();
        var spans = new List<ReviewPromptSpan> { new("brief-template", 0, start) };
        var offset = 0;
        // Older packs can list a shard before its check context. Keep those source labels for retention (#309).
        var packSpans = request.PackSpans ?? [new("unknown-context", 0, pack.Length)];
        foreach (var span in packSpans.OrderBy(s => s.Start))
        {
            if (span.Start >= pack.Length) break;
            if (span.Start < offset || span.Length <= 0) continue;
            Append("pack-template", offset, span.Start);
            offset = span.Start + Math.Min(span.Length, pack.Length - span.Start);
            Append(span.Source, span.Start, offset);
        }
        Append("pack-template", offset, pack.Length);
        spans.Add(new("brief-template", start, prompt.Length - start));
        return spans;

        void Append(string source, int from, int to)
        {
            if (from > 0 && from < to && pack[from - 1] == '\r' && pack[from] == '\n') from++;
            var length = pack[from..to].ReplaceLineEndings("\n").Length;
            if (length == 0) return;
            spans.Add(new(source, start, length));
            start += length;
        }
    }

    /// <summary>
    /// The checkout to cut the worktree from: the repo row's <c>LocalPath</c>, else a local-git subject's own
    /// path, else a GitHub repo's mirror under <c>MirrorRoot</c>, else none.
    /// </summary>
    public static string? RepoPath(ReviewAgentRequest request, ReviewAgentSettings options) =>
        options.FindRepo(request.Repo)?.LocalPath is { Length: > 0 } configured ? configured
        : request.Host == ReviewHost.Local && !string.IsNullOrWhiteSpace(request.LocalPath) ? request.LocalPath
        : request.Host == ReviewHost.GitHub ? MirrorPath(options.MirrorRoot, request.Repo)
        : null;

    /// <summary>The bare mirror path; see <see cref="ReviewAgentSettings.MirrorPath"/>.</summary>
    public static string? MirrorPath(string? root, string repo) => ReviewAgentSettings.MirrorPath(root, repo);

    private void Finish(Run run, string? text, ReviewAgentUsage? usage, string? error)
    {
        lock (run)
        {
            // GitHub #164: a capped call may have written nothing; it still completes (with no findings).
            if (error is null && string.IsNullOrWhiteSpace(text) && run.Cap is null)
                error = "The reviewer answered nothing.";
            run.Text = text;
            run.Usage = usage;
            run.Error = error;
            run.FinishedAt = _time.GetUtcNow();
        }

        run.Finished.TrySetResult();
    }

    private void Fail(Run run, ReviewAgentRequest request, string error)
    {
        _logger.LogWarning("Review run {RunId} reviewer {Group}: {Error}", request.RunId, request.GroupKey, error);
        Finish(run, null, null, error);
    }

    /// <summary>Drops finished runs older than <see cref="Retention"/>.</summary>
    private void Forget()
    {
        var cutoff = _time.GetUtcNow() - Retention;
        foreach (var (key, run) in _runs)
        {
            // GitHub #279: the abandon source stays registered on the server's stop until it is disposed.
            if (run.FinishedAt is { } finished && finished < cutoff && _runs.TryRemove(key, out _))
                run.Abandon?.Dispose();
        }

        _warmups.Forget(cutoff);
        foreach (var (handle, at) in _recoveredStops)
        {
            if (at < cutoff)
                _recoveredStops.TryRemove(handle, out _);
        }

        foreach (var (id, totals) in _sessions)
        {
            if (totals.At < cutoff)
                _sessions.TryRemove(id, out _);
        }

        foreach (var (id, forkBase) in _forkBases)
        {
            if (forkBase.At < cutoff && forkBase.Gate.CurrentCount == 1)
                _forkBases.TryRemove(id, out _);
        }
    }

    private static void TryDelete(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>GitHub #162: one shared working folder: its holders, and everyone holding or waiting for it.</summary>
    private sealed class SharedFolder
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public int Users { get; set; }
        public int References { get; set; }

        /// <summary>GitHub #232: the package checkouts cut into the folder, removed before it.</summary>
        public IReadOnlyList<(string RepoPath, string Directory)> Packages { get; set; } = [];
    }

    /// <summary>GitHub #342: a fork base session: its base call's reported totals (or its failure) and when it last touched the cache.</summary>
    private sealed class ForkBase
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public ClaudeCliResult? Totals { get; set; }
        public string? Failure { get; set; }
        public DateTimeOffset At { get; set; }
    }

    private sealed class Run(string model)
    {
        public string Model { get; } = model;

        /// <summary>GitHub #330: the call's handle, the key its answer is saved under.</summary>
        public string Handle { get; init; } = "";

        /// <summary>GitHub #330: an answered call's transcripts and records, written after its answer is saved; null once written.</summary>
        public Func<Task>? Record { get; set; }
        public ReviewPrefixWarmups.Gate? Lead { get; set; }
        public DateTime? StartedAt { get; set; }
        public ReviewCliLiveUsage LiveUsage { get; } = new();
        public Task? Work { get; set; }
        public string? Text { get; set; }
        public ReviewAgentUsage? Usage { get; set; }
        public string? Error { get; set; }
        public DateTimeOffset? FinishedAt { get; set; }

        /// <summary>GitHub #164: the call's caps, the stop they trip, the cap that tripped it, and the cap record of a capped call.</summary>
        public ReviewCallLimits? Caps { get; set; }
        public CancellationTokenSource? CapStop { get; set; }
        public string? CapLimit { get; set; }
        public ReviewCallCap? Cap { get; set; }

        /// <summary>
        /// GitHub #279: stopped because a push superseded the round; taken by a poll (its walk records the usage); the stop for a call
        /// not yet in its model call, linked to the server's own (disposed when the run is forgotten); set once the call has ended.
        /// </summary>
        public bool Stopped { get; set; }
        public bool Taken { get; set; }
        public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationTokenSource? Abandon { get; set; }
    }
}
