using Antiphon.Server.Application.Review.Decisions;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Execution;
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
/// </summary>
public sealed class CliReviewAgentRunner : IReviewAgentRunner, IDisposable, IAsyncDisposable
{
    public const string HandlePrefix = "cli:";
    public const string Provider = "claude-cli";
    internal const string UnpricedBasis = "unpriced";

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
    private readonly SemaphoreSlim _slots;
    private readonly CancellationTokenSource _stopping = new();
    private readonly ConcurrentDictionary<string, Run> _runs = new(StringComparer.Ordinal);
    private readonly string _root;
    private readonly IReviewArtifactStore? _artifacts;
    private readonly IOptions<ReviewTracePropagationSettings>? _propagation;
    private readonly bool _excludePullRequestText;
    private static readonly DiagnosticsRedactor Redactor = new(includePaths: true);

    /// <param name="propagation">GitHub #129: <c>Review:Trace:Propagation</c>; null (or off) launches without trace variables.</param>
    public CliReviewAgentRunner(IClaudeCli cli, IReviewCheckout checkout, IOptions<ReviewAgentSettings> settings, TimeProvider time,
        ILogger<CliReviewAgentRunner> logger, string? workRoot = null, IReviewArtifactStore? artifacts = null,
        IOptions<ReviewTracePropagationSettings>? propagation = null, IOptions<ReviewArtifactSettings>? artifactSettings = null)
    {
        _cli = cli;
        _checkout = checkout;
        _settings = settings;
        _time = time;
        _logger = logger;
        _artifacts = artifacts;
        _propagation = propagation;
        _excludePullRequestText = artifactSettings?.Value.ExcludePullRequestText == true;
        _slots = new SemaphoreSlim(Math.Max(1, settings.Value.Cli.MaxParallel));
        _root = string.IsNullOrWhiteSpace(workRoot) ? Path.Combine(Path.GetTempPath(), "antiphon-review-cli") : workRoot;
    }

    public Task<ReviewAgentResult> RunAsync(ReviewAgentRequest request, CancellationToken ct)
    {
        Forget();
        string id;
        if (request.Handle is { Length: > 0 } handle)
        {
            var separator = handle.LastIndexOf(':');
            if (_runs.ContainsKey(handle) || !request.StartReservedRetry || separator <= HandlePrefix.Length
                || !Guid.TryParseExact(handle[(separator + 1)..], "N", out var retryId) || !_runs.ContainsKey(handle[..separator]))
                return Task.FromResult(Poll(request, handle));

            // Only the server that still holds the preceding attempt can start the reserved retry.
            id = retryId.ToString("N");
        }
        else
        {
            id = Guid.NewGuid().ToString("N");
        }

        // GitHub #120: an unknown profile, or one that cannot keep the reviewer read-only, is refused here, before a
        // checkout or a process: the node fails with the reason.
        var (name, source) = _settings.Value.CliProfileFor(request.CliProfile, request.GroupKey, request.Repo, request.ModelProfile);
        ReviewCliProfile profile;
        try
        {
            profile = ReviewCliProfiles.RequireReadOnly(name);
        }
        catch (CliProfileRefusedException ex)
        {
            throw new ReviewAgentRunnerException($"Reviewer {request.GroupKey} was not started ({source} CLI profile): {ex.Message}");
        }

        // GitHub #143: a tier the profile has no row for takes the nearest more capable tier's row, and the log says so.
        var model = _settings.Value.CliModelFor(profile, request.Tier);
        var run = new Run(model.Value);
        var key = string.IsNullOrEmpty(request.Handle) ? HandlePrefix + id : request.Handle;
        if (!_runs.TryAdd(key, run))
            return Task.FromResult(Poll(request, key));
        run.Work = Task.Run(() => ExecuteAsync(request, profile, id, run, _stopping.Token), CancellationToken.None);
        _logger.LogInformation("Review run {RunId} reviewer {Group}: started {Cli} ({Model}, {Source} profile {Profile}, tier {Tier}{Fallback}) as {Handle} at {HeadSha}",
            request.RunId, request.GroupKey, profile.Label, model.Value, source, profile.Name, request.Tier,
            model.FallbackNote is { } note ? $", fell back {note}" : "", key, request.HeadSha);
        return Task.FromResult(ReviewAgentResult.Pending(key));
    }

    internal static string ReserveRetryHandle(string previousHandle) => $"{previousHandle}:{Guid.NewGuid():N}";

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

    private ReviewAgentResult Poll(ReviewAgentRequest request, string handle)
    {
        if (!_runs.TryGetValue(handle, out var run))
        {
            throw new ReviewAgentRunnerException(
                $"Reviewer run {handle} for group {request.GroupKey} is not known to this server: it was lost (most likely in a server restart, " +
                "or the reviewer transport changed). Refresh the run to rerun the review.");
        }

        lock (run)
        {
            if (run.FinishedAt is null)
                return ReviewAgentResult.Pending(handle);
            if (run.Error is { } error)
                throw new ReviewAgentRunnerException(error);
            return ReviewAgentResult.Completed(run.Text!, run.Usage);
        }
    }

    private static (decimal CostUsd, string Basis, string? UnpricedReason) PriceCodex(
        ReviewAgentCliSettings settings, string requestedModel, ClaudeCliResult answer)
    {
        var model = requestedModel.Trim();
        if (model.Length == 0 || model.Equals("unknown", StringComparison.OrdinalIgnoreCase)
            || answer.Model.Equals("unknown", StringComparison.OrdinalIgnoreCase))
            return (0m, UnpricedBasis, "model-not-explicit");
        if (!settings.Profiles.TryGetValue(ReviewCliProfiles.CodexName, out var profile)
            || !profile.Prices.TryGetValue(model, out var rates))
            return (0m, UnpricedBasis, "model-price-missing");
        if (rates is not { InputPerMillionUsd: decimal inputRate, CachedInputPerMillionUsd: decimal cachedRate,
                OutputPerMillionUsd: decimal outputRate } || inputRate < 0m || cachedRate < 0m || outputRate < 0m)
            return (0m, UnpricedBasis, "model-price-invalid");
        if (answer.CodexUsage is not { InputTokens: long input, CachedInputTokens: long cached, OutputTokens: long output }
            || input < 0 || cached < 0 || output < 0 || cached > input || (input == 0 && output == 0))
            return (0m, UnpricedBasis, "usage-invalid");

        // In microdollars these are integer token counts times the exact per-million rates.
        // Align the decimal coefficients before multiplying or adding so neither operation can
        // round a value just below half a microdollar onto the midpoint.
        var total = (input - cached) * RateCoefficient(inputRate) + cached * RateCoefficient(cachedRate)
            + output * RateCoefficient(outputRate);
        var scale = BigInteger.Pow(10, 28);
        var roundedMicrodollars = (total + scale / 2) / scale;
        return roundedMicrodollars <= (BigInteger)(ReviewRunUsage.MaxStoredCostUsd * 1_000_000m)
            ? ((decimal)roundedMicrodollars / 1_000_000m, ReviewRunUsage.EstimatedBasis, null)
            : (0m, UnpricedBasis, "price-out-of-range");

        static BigInteger RateCoefficient(decimal rate)
        {
            Span<int> bits = stackalloc int[4];
            decimal.GetBits(rate, bits);
            var coefficient = ((BigInteger)(uint)bits[2] << 64) | ((BigInteger)(uint)bits[1] << 32) | (uint)bits[0];
            return coefficient * BigInteger.Pow(10, 28 - ((bits[3] >> 16) & 0xff));
        }
    }

    private async Task ExecuteAsync(ReviewAgentRequest request, ReviewCliProfile profile, string id, Run run, CancellationToken stopping)
    {
        var options = _settings.Value;
        var model = run.Model;
        var call = string.IsNullOrWhiteSpace(model) ? profile.Label : $"{profile.Label} {model}";
        // The default profile's request stays exactly what it was before GitHub #120 (no profile name on it).
        var requested = profile.Name == ReviewCliProfiles.ClaudeCodeName ? null : profile.Name;
        var timeout = TimeSpan.FromMinutes(Math.Max(1, options.TimeoutMinutes));
        var acquired = false;
        try
        {
            await _slots.WaitAsync(stopping);
            acquired = true;
            lock (run)
                run.StartedAt = _time.GetUtcNow().UtcDateTime;
            var directory = Path.Combine(_root, id);
            var repoPath = RepoPath(request, options);
            var remote = request.Host == ReviewHost.GitHub
                ? new ReviewCheckoutRemote(request.Repo, CreateMirror: repoPath is not null && repoPath == MirrorPath(options.MirrorRoot, request.Repo))
                : null;
            if (repoPath is not null)
                await _checkout.AddAsync(repoPath, remote, request.Host == ReviewHost.GitHub ? request.PrNumber : null, request.HeadSha, directory, stopping);
            else
                Directory.CreateDirectory(directory);

            try
            {
                var (prompt, _, packStart) = DelegationReviewAgentRunner.FormatBrief(request, options,
                    inlineLimit: int.MaxValue, hasCheckout: repoPath is not null);
                // GitHub #129: TRACEPARENT (and Claude Code's own trace export) only with Review:Trace:Propagation on.
                var environment = ReviewTracePropagation.ForReviewer(_propagation?.Value, request.RunId, request.NodeExecutionId,
                    claudeCode: profile.Name == ReviewCliProfiles.ClaudeCodeName);
                var (answer, cost, basis, unpricedReason) = await CallAsync(request,
                    new(prompt, model, ReviewerTools, directory, timeout, requested) { LaunchEnvironment = environment },
                    packStart!.Value, profile, run, options.Cli, stopping);
                Finish(run, answer.Text, new ReviewAgentUsage(profile.Provider, answer.Model, ReviewTransport.OneShot, answer.InputTokens,
                    answer.OutputTokens, cost, basis, answer.CliName, answer.CliVersion), null);
                _logger.LogInformation("Review run {RunId} reviewer {Group}: {Cli} {Model} answered ({InputTokens} in, {OutputTokens} out, ${CostUsd}; {CostBasis}; {UnpricedReason}; {CliName} {CliVersion})",
                    request.RunId, request.GroupKey, profile.Label, answer.Model, answer.InputTokens, answer.OutputTokens, cost, basis,
                    unpricedReason, answer.CliName, answer.CliVersion);
            }
            finally
            {
                using var cleanup = new CancellationTokenSource(CleanupBudget);
                if (repoPath is not null)
                    await _checkout.RemoveAsync(repoPath, directory, cleanup.Token);
                TryDelete(directory);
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
            Fail(run, request, $"Reviewer {request.GroupKey} was stopped because the server is shutting down; Refresh the run to rerun it.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Review run {RunId} reviewer {Group}: the one-shot reviewer could not run", request.RunId, request.GroupKey);
            Fail(run, request, $"Reviewer {request.GroupKey} ({call}) could not run: {ex.Message}");
        }
        finally
        {
            if (acquired)
                _slots.Release();
        }
    }

    private async Task<(ClaudeCliResult Answer, decimal Cost, string Basis, string? UnpricedReason)> CallAsync(
        ReviewAgentRequest request, ClaudeCliRequest call, int packStart, ReviewCliProfile profile, Run run, ReviewAgentCliSettings settings,
        CancellationToken ct)
    {
        async Task<(ClaudeCliResult Answer, decimal Cost, string Basis, string? UnpricedReason)> CallAndPriceAsync(ClaudeCliRequest invocation)
        {
            var result = await _cli.RunAsync(invocation, ct);
            var (cost, basis, reason) = profile.Name == ReviewCliProfiles.CodexName
                ? PriceCodex(settings, invocation.Model, result)
                : (ClaudeCliCostBasis.Price(result.CostUsd, settings.PriceMultiplier), ClaudeCliCostBasis.Resolve(settings.CostBasis), null);
            return (result, cost, basis, reason);
        }

        call = call with
        {
            CaptureEventLineAsync = line =>
            {
                lock (run)
                    run.LiveUsage.Capture(line);
                return Task.CompletedTask;
            },
        };
        var artifactLocation = request.ArtifactLocation;
        if (artifactLocation is null && request.NodeExecutionId is { } id && request.NodeStartedAt is { } date)
            artifactLocation = new(request.RunId, id, request.Iteration, date);
        if (_artifacts is not { Enabled: true } || artifactLocation is not { } location)
            return await CallAndPriceAsync(call);

        int lastRetained;
        try
        {
            lastRetained = (await _artifacts.ListAsync(location, ct)).Select(part => part.Attempt).DefaultIfEmpty().Max();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("Could not list artifacts for review execution {ExecutionId}: {ErrorType}",
                location.ExecutionId, ex.GetType().Name);
            return await CallAndPriceAsync(call);
        }
        var attempt = Math.Max(request.Attempt, lastRetained + 1);
        await ReviewPromptArtifacts.WriteAsync(_artifacts, location, attempt, call.Prompt,
            PromptSpans(request, call.Prompt, packStart), _excludePullRequestText, null, ct);
        var transcript = _excludePullRequestText ? null : new ReviewCliTranscript(_artifacts, location, attempt, _time);
        ReviewCliTranscript? native = null;
        using var snapshotStop = new CancellationTokenSource();
        var snapshots = transcript?.PublishPartialAsync(snapshotStop.Token) ?? Task.CompletedTask;
        var start = Stopwatch.GetTimestamp();
        ClaudeCliRawOutput? raw = null;
        (ClaudeCliResult Answer, decimal Cost, string Basis, string? UnpricedReason)? completion = null;
        string? error = null;
        var timedOut = false;
        try
        {
            completion = await CallAndPriceAsync(call with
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
                    await call.CaptureEventLineAsync!(line);
                    if (transcript is not null) await transcript.CaptureAsync(line);
                },
            });
            return completion.Value;
        }
        catch (ClaudeCliException ex)
        {
            error = ex.Message;
            timedOut = ex.TimedOut;
            throw;
        }
        finally
        {
            await snapshotStop.CancelAsync();
            await snapshots;
            var answer = completion?.Answer;
            var status = answer is not null ? "completed" : timedOut ? "timed_out" : ct.IsCancellationRequested ? "cancelled" : "failed";
            if (transcript is not null) await transcript.FinishAsync(status, CancellationToken.None);
            if (native is not null)
                await native.FinishAsync(status, CancellationToken.None);
            var costMetadata = profile.Name == ReviewCliProfiles.CodexName && completion is { } priced
                ? FormattableString.Invariant($"Recorded cost USD: {priced.Cost}\nCost basis: {priced.Basis}")
                : $"Reported cost USD: {answer?.CostUsd}";
            var metadata = $"Provider: {profile.Provider}\nTransport: OneShot\nModel: {answer?.Model ?? call.Model}\n" +
                $"CLI: {profile.Name} {answer?.CliVersion}\nDuration: {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F0} ms\n" +
                $"Exit code: {raw?.ExitCode}\nTokens: {answer?.InputTokens} in, {answer?.OutputTokens} out\n" +
                $"{costMetadata}\nStatus: {status}";
            var text = _excludePullRequestText ? metadata : $"{metadata}\nError: {error}\n\nStderr:\n{raw?.Stderr}\n\nParsed answer:\n{answer?.Text}";
            await _artifacts.WriteAsync(location, attempt, _excludePullRequestText ? ReviewArtifactParts.OutputMetadata : "output", Redactor.Redact(text), CancellationToken.None);
            await ReviewModelCallArtifacts.RecordRetainedAsync(_artifacts, location, attempt, _excludePullRequestText,
                "reviewer", profile.Provider, "OneShot", answer?.Model ?? call.Model, status);
        }
    }

    internal static IReadOnlyList<ReviewPromptSpan> PromptSpans(ReviewAgentRequest request, string prompt, int? packStart)
    {
        if (packStart is not { } start)
            return [new("brief-template", 0, prompt.Length)];

        var pack = request.Pack.TrimEnd();
        var spans = new List<ReviewPromptSpan> { new("brief-template", 0, start) };
        var offset = 0;
        foreach (var span in request.PackSpans ?? [new("unknown-context", 0, pack.Length)])
        {
            if (span.Start >= pack.Length) break;
            Append("pack-template", offset, span.Start);
            offset = Math.Min(span.Start + span.Length, pack.Length);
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

    /// <summary>
    /// <c>{root}/{owner}/{name}.git</c>, lower-cased (GitHub names are case-insensitive); null without a root
    /// or for a repo that is not a plain <c>owner/name</c> of letters, digits, <c>-</c>, <c>_</c> and <c>.</c>.
    /// </summary>
    public static string? MirrorPath(string? root, string repo)
    {
        if (string.IsNullOrWhiteSpace(root))
            return null;
        var parts = repo.Trim().ToLowerInvariant().Split('/');
        if (parts.Length != 2 || parts.Any(p => p.Length == 0 || p is "." or ".." || !p.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')))
            return null;
        return Path.Combine(root.Trim(), parts[0], parts[1] + ".git");
    }

    private void Finish(Run run, string? text, ReviewAgentUsage? usage, string? error)
    {
        lock (run)
        {
            if (error is null && string.IsNullOrWhiteSpace(text))
                error = "The reviewer answered nothing.";
            run.Text = text;
            run.Usage = usage;
            run.Error = error;
            run.FinishedAt = _time.GetUtcNow();
        }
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
            if (run.FinishedAt is { } finished && finished < cutoff)
                _runs.TryRemove(key, out _);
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

    private sealed class Run(string model)
    {
        public string Model { get; } = model;
        public DateTime? StartedAt { get; set; }
        public ReviewCliLiveUsage LiveUsage { get; } = new();
        public Task? Work { get; set; }
        public string? Text { get; set; }
        public ReviewAgentUsage? Usage { get; set; }
        public string? Error { get; set; }
        public DateTimeOffset? FinishedAt { get; set; }
    }
}
