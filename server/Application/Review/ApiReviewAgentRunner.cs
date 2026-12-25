using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #173: the reviewer agents (design 4.7) on the <c>api</c> transport: a reviewer group is answered by direct calls to a model
/// API (<c>Review:Agents:Api</c>: <c>anthropic-messages</c> or <c>openai-chat</c>, through the LLM proxy or the vendor) instead of
/// a CLI agent. Like the <c>cli</c> transport, a first call starts the reviewer in the background under an <c>api:&lt;guid&gt;</c>
/// handle and returns <see cref="ReviewAgentStatus.Pending"/>; a poll completes with the answer and its usage. The prompt is the
/// same brief and pack the CLI reviewers get, cut into the shared prefix (the brief and the pack's shared section), the group's
/// checks, and the rest; the <c>anthropic-messages</c> dialect puts a prompt-cache breakpoint after each of the first two, and
/// the prefix warm-up (GitHub #162, <c>Review:Reviewers:PrefixWarmup</c>) gives the first reviewer of an iteration a chance to
/// warm the cache before the others start.
/// <para>GitHub #173 follow-up: each call is single shot unless its tool loop is on (<see cref="ReviewAgentApiSettings.ToolLoopFor"/>):
/// with <c>Review:Agents:Api:ToolLoop</c> <c>plan</c> (the default) when the context plan (#172) says the pack is insufficient (a changed
/// production file or a caller or consumer outside it, or a caller search cut short), with <c>on</c> (or <c>Tools</c>) always; an eval
/// variant's <c>reviewerToolLoop</c> wins for its runs. The choice and why ride on the result, the reviewer's output and its metadata.</para>
/// <para>With the tool loop on, the model may call <c>Read</c> and <c>Grep</c>, which Antiphon
/// runs read-only (<see cref="ReviewApiTools"/>) in a detached checkout of the head cut as the <c>cli</c> reviewers' is, under
/// the per-call caps (GitHub #164, <c>Review:Reviewers:Limits</c>: turns, input tokens, cost, minutes); a call that reaches a cap
/// stops cleanly and completes with its partial output and the cap. Each model call keeps its own record (GitHub #171: request,
/// response, usage split, cost and the proxy's call id), and the tool calls are kept as a transcript, so the eval's read columns
/// (GitHub #172) count them. The answer is the same <c>review-findings/1</c> document the CLI reviewers return. Runs live in
/// memory: a handle from before a restart is reported lost.</para>
/// </summary>
public sealed class ApiReviewAgentRunner : IReviewAgentRunner, IDisposable, IAsyncDisposable
{
    public const string HandlePrefix = "api:";

    /// <summary>The system text: the same for every group, so it is part of the cached prefix.</summary>
    public const string SystemPrompt =
        "You are a reviewer for the Antiphon review engine. You only read: you never edit, build, run or delegate. "
        + "Your answer is the review-findings document the brief describes.";

    /// <summary>Added to <see cref="SystemPrompt"/> when the tool loop is on.</summary>
    public const string ToolsNote =
        " You can call Read and Grep on the reviewed checkout (repository-relative paths). Use them only when a check needs code the "
        + "context pack does not show.";

    public static readonly TimeSpan Retention = TimeSpan.FromHours(6);
    private static readonly TimeSpan CleanupBudget = TimeSpan.FromMinutes(1);
    private static readonly DiagnosticsRedactor Redactor = new(includePaths: true);

    private readonly IReadOnlyList<IReviewApiModel> _models;
    private readonly IReviewCheckout _checkout;
    private readonly IOptions<ReviewAgentSettings> _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<ApiReviewAgentRunner> _logger;
    private readonly IReviewArtifactStore? _artifacts;
    private readonly bool _excludePullRequestText;
    private readonly IOptions<ReviewReviewerSettings>? _reviewers;
    private readonly ReviewPrefixWarmups _warmups;
    private readonly ReviewReviewerSlots _slots;
    private readonly CancellationTokenSource _stopping = new();
    private readonly ConcurrentDictionary<string, Run> _runs = new(StringComparer.Ordinal);
    private readonly string _root;

    public ApiReviewAgentRunner(IEnumerable<IReviewApiModel> models, IReviewCheckout checkout, IOptions<ReviewAgentSettings> settings,
        TimeProvider time, ILogger<ApiReviewAgentRunner> logger, IReviewArtifactStore? artifacts = null,
        IOptions<ReviewArtifactSettings>? artifactSettings = null, IOptions<ReviewReviewerSettings>? reviewers = null, string? workRoot = null,
        IOptions<ReviewEvalBudgetSettings>? evals = null)
    {
        _models = models.ToList();
        _checkout = checkout;
        _settings = settings;
        _time = time;
        _logger = logger;
        _artifacts = artifacts;
        _excludePullRequestText = artifactSettings?.Value.ExcludePullRequestText == true;
        _reviewers = reviewers;
        _warmups = new ReviewPrefixWarmups(reviewers, time, logger);
        // CARD-2524: live reviewers take a free slot first; eval reviewers hold at most Review:Evals:MaxParallel of them.
        _slots = new ReviewReviewerSlots(settings.Value.Api.MaxParallel, (evals?.Value ?? new ReviewEvalBudgetSettings()).MaxParallel);
        _root = string.IsNullOrWhiteSpace(workRoot) ? Path.Combine(Path.GetTempPath(), "antiphon-review-api") : workRoot;
    }

    /// <summary>CARD-2316: the handle a first launch runs under, minted now so the walk commits it before the call starts.</summary>
    public string? ReserveHandle(ReviewAgentRequest request) => HandlePrefix + Guid.NewGuid().ToString("N");

    public Task<ReviewAgentResult> RunAsync(ReviewAgentRequest request, CancellationToken ct)
    {
        Forget();
        if (request.Handle is { Length: > 0 } handle)
            return Task.FromResult(Poll(request, handle));
        // CARD-2316: a launch under a reservation already running here (its walk lost the acknowledgement) polls that call.
        var reserved = request.ReservedHandle is { Length: > 0 } r && r.StartsWith(HandlePrefix, StringComparison.Ordinal) ? r : null;
        if (reserved is not null && _runs.ContainsKey(reserved))
            return Task.FromResult(Poll(request, reserved));

        var options = _settings.Value;
        var api = options.Api;
        var model = api.ModelFor(request.Tier, options.TierLadder(request.Tier));
        if (model.Value.Length == 0)
            throw new ReviewAgentRunnerException($"Reviewer {request.GroupKey} was not started: {ReviewAgentSettings.SectionName}:Api names no model " +
                $"(set Model, or Models for tier {request.Tier}).");
        var client = _models.FirstOrDefault(m => m.Serves(api.Dialect))
            ?? throw new ReviewAgentRunnerException($"Reviewer {request.GroupKey} was not started: {ReviewAgentSettings.SectionName}:Api:Dialect " +
                $"'{api.Dialect}' is not served; use {ReviewCompletionDialects.AnthropicMessages} or {ReviewCompletionDialects.OpenAiChat}.");
        var endpoint = Endpoint(api, model.Value);
        var id = reserved?[HandlePrefix.Length..] ?? Guid.NewGuid().ToString("N");
        var key = HandlePrefix + id;
        // GitHub #173 follow-up: single shot, or the tool loop when the context plan says the pack is insufficient (ToolLoop plan).
        var toolLoop = api.ToolLoopFor(request.ToolLoop, request.PackCoverage);
        var run = new Run(id, endpoint.Model) { ToolLoop = toolLoop };
        if (!_runs.TryAdd(key, run))
            return Task.FromResult(Poll(request, key));
        // GitHub #162: the first reviewer per run iteration, endpoint and model writes the shared prefix; the others follow it.
        var (lead, follow) = _warmups.Join($"{request.RunId:N}/{request.Iteration}/api/{endpoint.Provider}/{endpoint.Dialect}/{endpoint.Model}");
        run.Lead = lead;
        // GitHub #279: a push that supersedes the round before the model call starts abandons the call through this source.
        run.Abandon = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
        run.Work = Task.Run(() => ExecuteAsync(request, client, endpoint, toolLoop.On, api.MaxToolOutputChars, run, follow, run.Abandon.Token),
            CancellationToken.None);
        _logger.LogInformation("Review run {RunId} reviewer {Group}: started {Dialect} {Model} ({Provider}, tier {Tier}{Fallback}, {ToolLoop}) as {Handle} at {HeadSha}",
            request.RunId, request.GroupKey, endpoint.Dialect, endpoint.Model, endpoint.Provider, request.Tier,
            model.FallbackNote is { } note ? $", fell back {note}" : "", toolLoop.Describe(), key, request.HeadSha);
        return Task.FromResult(ReviewAgentResult.Pending(key));
    }

    /// <summary>The run behind <paramref name="handle"/>, for tests that wait on it; null when unknown.</summary>
    public Task? Completion(string handle) => _runs.TryGetValue(handle, out var run) ? run.Work : null;

    public void Dispose() => _stopping.Cancel();

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();
        try
        {
            await Task.WhenAll(_runs.Values.Select(run => run.Work ?? Task.CompletedTask)).WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (TimeoutException)
        {
        }
    }

    /// <summary>The endpoint the reviewer's calls go to, from <c>Review:Agents:Api</c> and the model its tier resolved to.</summary>
    internal static ReviewApiEndpoint Endpoint(ReviewAgentApiSettings api, string model) =>
        new(string.IsNullOrWhiteSpace(api.Provider) ? "review-api" : api.Provider.Trim(), api.Dialect.Trim(), api.BaseUrl, model, api.ApiKeyConfigKey)
        {
            ApiKey = api.ApiKey,
            MaxOutputTokens = api.MaxOutputTokens,
            Effort = api.Effort,
            AuthScheme = api.AuthScheme,
            ApiVersion = api.ApiVersion,
            ProxyMetadata = api.ProxyMetadata,
            InputPricePerMillionUsd = api.InputPricePerMillionUsd,
            OutputPricePerMillionUsd = api.OutputPricePerMillionUsd,
            CacheReadPricePerMillionUsd = api.CacheReadPricePerMillionUsd,
            CacheWritePricePerMillionUsd = api.CacheWritePricePerMillionUsd,
        };

    /// <summary>The prompt: the brief as the CLI reviewers get it, its parts, and where the pack starts in it.</summary>
    internal sealed record ApiPrompt(string System, string Text, int? PackStart, IReadOnlyList<ReviewApiSegment> Segments)
    {
        /// <summary>GitHub #162 follow-up: the shared prefix (the first part when the pack is inline), else empty.</summary>
        public string Shared => PackStart is null ? "" : Segments.FirstOrDefault()?.Text ?? "";
    }

    /// <summary>
    /// The reviewer's prompt: the brief with the pack inline (the same text the <c>cli</c> transport sends), cut into the shared
    /// prefix (everything up to the end of the pack's shared section, which every group of the iteration sends byte for byte), the
    /// group's own part up to the end of its checks, and the rest (its policy and the group footer). The first two carry a cache
    /// breakpoint. Without pack spans, the brief ahead of the pack is the shared prefix. GitHub #162 follow-up: with
    /// <paramref name="sharedAsSystem"/> (<c>Review:Reviewers:PrefixAsSystemPrompt</c> = <c>auto</c>, the default) the shared prefix is a
    /// system part (its own cached system block for <c>anthropic-messages</c>).
    /// </summary>
    internal static ApiPrompt Prompt(ReviewAgentRequest request, ReviewAgentSettings options, bool tools, bool sharedAsSystem = true)
    {
        var (text, _, packStart) = DelegationReviewAgentRunner.FormatBrief(request, options, inlineLimit: int.MaxValue, hasCheckout: tools);
        var system = SystemPrompt + (tools ? ToolsNote : "");
        var segments = Cut(request, text, packStart);
        if (sharedAsSystem && packStart is not null && segments.Count > 1)
            segments = [segments[0] with { System = true }, .. segments.Skip(1)];
        return new(system, text, packStart, segments);
    }

    /// <summary>
    /// GitHub #181: <paramref name="text"/> (a brief with its pack inline from <paramref name="packStart"/>) cut as <see cref="Prompt"/> sends
    /// it: the shared prefix and the group's part up to the end of its checks, each with a cache breakpoint, then the rest. One piece
    /// when the pack is not inline.
    /// </summary>
    internal static IReadOnlyList<ReviewApiSegment> Cut(ReviewAgentRequest request, string text, int? packStart)
    {
        if (ReviewPromptPrefix.SharedEnd(request, text, packStart) is not { } shared)
            return [new(text)];

        var checks = ReviewPromptPrefix.ChecksEnd(request, text, packStart) is { } end && end > shared ? end : (int?)null;
        var segments = new List<ReviewApiSegment> { new(text[..shared], CacheBreakpoint: true) };
        if (checks is { } cut)
        {
            segments.Add(new(text[shared..cut], CacheBreakpoint: true));
            segments.Add(new(text[cut..]));
        }
        else
        {
            segments.Add(new(text[shared..]));
        }

        return segments.Where(s => s.Text.Length > 0).ToList();
    }

    private ReviewAgentResult Poll(ReviewAgentRequest request, string handle)
    {
        if (!_runs.TryGetValue(handle, out var run))
        {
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
            // GitHub #164: a capped call completes with its partial text and the cap. GitHub #173 follow-up: and its tool loop or single shot.
            return ReviewAgentResult.Completed(run.Text ?? "", run.Usage) with { Cap = run.Cap, ToolLoop = run.ToolLoop };
        }
    }

    /// <summary>
    /// GitHub #279: a push superseded the round. A call in its model calls is stopped like a capped one: its finished turns keep the
    /// usage the provider reported, and the turn in flight is estimated from the request it sent (flagged <c>estimate</c>). One that
    /// finished before anyone polled it returns its usage; one that has not reached its model call is abandoned and returns null.
    /// Each handle is stopped once.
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
            run.StopLimit = ReviewCallLimits.Superseded;
            (stop, abandon) = (run.CallStop, run.Abandon);
        }

        try
        {
            if (stop is null)
            {
                // Not yet in its model calls (waiting for a slot, the warm-up or the checkout): nothing was spent.
                if (abandon is not null)
                    await abandon.CancelAsync();
                return null;
            }

            await stop.CancelAsync();
        }
        catch (ObjectDisposedException)
        {
            // The loop ended meanwhile: its own usage is returned below.
        }

        try
        {
            await run.Finished.Task.WaitAsync(CliReviewAgentRunner.StopWait, ct);
        }
        catch (TimeoutException)
        {
            _logger.LogWarning("Reviewer {Handle} did not stop within {Seconds} s of its round being superseded; its usage is not recorded",
                handle, CliReviewAgentRunner.StopWait.TotalSeconds);
        }
        lock (run)
            return run.FinishedAt is not null ? run.Usage : null;
    }

    private async Task ExecuteAsync(ReviewAgentRequest request, IReviewApiModel client, ReviewApiEndpoint endpoint, bool toolsOn, int maxToolChars,
        Run run, ReviewPrefixWarmups.Gate? follow, CancellationToken stopping)
    {
        var options = _settings.Value;
        var call = $"{endpoint.Dialect} {endpoint.Model}";
        var timeout = TimeSpan.FromMinutes(Math.Max(1, options.TimeoutMinutes));
        IDisposable? slot = null;
        string? directory = null;
        string? repoPath = null;
        IReadOnlyList<(string RepoPath, string Directory)> packages = [];
        try
        {
            if (follow is not null)
                await _warmups.FollowAsync(request, follow, stopping);
            slot = await _slots.WaitAsync(request.SlotKind, stopping);
            lock (run)
                run.StartedAt = _time.GetUtcNow().UtcDateTime;

            // The tool loop reads the head as the cli reviewers do: a detached checkout of the repo row, the local subject or the mirror.
            if (toolsOn && CliReviewAgentRunner.RepoPath(request, options) is { } path)
            {
                repoPath = path;
                directory = Path.Combine(_root, $"{request.RunId:N}-{request.Iteration}-{Safe(request.GroupKey)}-{run.Id[..8]}");
                if (Directory.Exists(directory))
                    TryDelete(directory);
                var remote = request.Host == ReviewHost.GitHub
                    ? new ReviewCheckoutRemote(request.Repo, CreateMirror: path == CliReviewAgentRunner.MirrorPath(options.MirrorRoot, request.Repo))
                    : null;
                await _checkout.AddAsync(path, remote, request.Host == ReviewHost.GitHub ? request.PrNumber : null, request.HeadSha, directory, stopping);
                // GitHub #232: the first-party package sources the packs offered, which the tool loop reads like the head.
                packages = await ReviewPackageFolders.AddAsync(_checkout, options, request, directory, _logger, stopping);
            }
            else if (toolsOn)
            {
                _logger.LogInformation("Review run {RunId} reviewer {Group}: no checkout to read (no repo path or mirror), so the tool loop is off",
                    request.RunId, request.GroupKey);
                lock (run)
                    run.ToolLoop = run.ToolLoop is { } chosen
                        ? chosen with { On = false, Reason = $"{chosen.Reason}; but there is no checkout to read (no repo path or mirror)" }
                        : null;
            }

            var tools = directory is null ? null : new ReviewApiTools(directory, maxToolChars);
            var prompt = Prompt(request, options, tools is not null, _reviewers?.Value.SharedPrefixAsSystem ?? true);
            run.Lead?.SetPrefixChars(prompt.Shared.Length);
            var caps = (_reviewers?.Value.Limits ?? new ReviewReviewerLimitSettings()).For(request.Tier, endpoint.Model, null, request.SettingsGroupKey);
            var target = await TargetAsync(request, prompt, stopping);
            // GitHub #162 follow-up: the cache affinity key a load-balancing gateway can route on, so the reviewers sharing the prefix
            // reach the backend that cached it.
            var affinity = ReviewPromptPrefix.AffinityHeader(_reviewers?.Value, request, prompt.Shared);
            var headers = affinity is { } header ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [header.Key] = header.Value } : null;
            var outcome = await LoopAsync(request, client, endpoint, prompt, tools, caps, timeout, target, run, headers, stopping);
            ReviewToolLoopChoice? toolLoop;
            lock (run)
                toolLoop = run.ToolLoop;
            await WriteOutputAsync(target, endpoint, outcome, toolLoop);

            var totals = outcome.Totals;
            // GitHub #162 follow-up: the first turn against the prompt cache, and how much of the shared prefix it read.
            var prefixCache = totals.First is { } first
                ? ReviewPrefixCacheUse.Measure(first.CacheReadTokens, first.CacheWriteTokens, first.UncachedInputTokens, prompt.Shared.Length,
                    prompt.Text.Length - prompt.Shared.Length)
                : null;
            var usage = new ReviewAgentUsage(endpoint.Provider, totals.ResolvedModel ?? endpoint.Model, ReviewTransport.Http, totals.Input,
                totals.Output, totals.Cost, "actual", CostSource: totals.CostSource)
            {
                CacheReadTokens = totals.CacheRead,
                CacheWriteTokens = totals.CacheWrite,
                UncachedInputTokens = totals.Input - totals.CacheRead - totals.CacheWrite,
                ThinkingTokens = totals.Thinking,
                Turns = totals.Turns,
                ToolCalls = totals.ToolCalls,
                // GitHub #201: the tool calls by tool name.
                Tools = totals.Tools.Count > 0 ? new Dictionary<string, int>(totals.Tools, StringComparer.Ordinal) : null,
                PrefixCache = prefixCache,
            };
            if (outcome.Cap is { } cap)
            {
                lock (run)
                    run.Cap = cap;
                if (cap.Limit == ReviewCallLimits.Superseded)
                    _logger.LogInformation("Review run {RunId} reviewer {Group}: {Call} was stopped: a push superseded the round; its usage so far is kept",
                        request.RunId, request.GroupKey, call);
                else
                    _logger.LogWarning("Review run {RunId} reviewer {Group}: {Call} was capped: {Cap}; its partial output is kept",
                        request.RunId, request.GroupKey, call, cap.Describe());
            }

            Finish(run, outcome.Text, usage, null);
            _logger.LogInformation("Review run {RunId} reviewer {Group}: {Call} answered in {Turns} turns with {ToolCalls} tool calls ({Input} in: " +
                "{CacheRead} cache read, {CacheWrite} cache written, {Uncached} uncached; {Output} out, {Thinking} thinking; ${Cost} from {CostSource}; " +
                "prefix hit {PrefixHit} of {PrefixTokens} tokens on the first turn; {ToolLoop})",
                request.RunId, request.GroupKey, call, totals.Turns, totals.ToolCalls, totals.Input, totals.CacheRead, totals.CacheWrite,
                totals.Input - totals.CacheRead - totals.CacheWrite, totals.Output, totals.Thinking, totals.Cost, totals.CostSource,
                prefixCache?.PrefixHitTokens, prefixCache?.PrefixTokens, toolLoop?.Describe());
        }
        catch (CompletionProviderException ex)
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
            _logger.LogError(ex, "Review run {RunId} reviewer {Group}: the api reviewer could not run", request.RunId, request.GroupKey);
            Fail(run, request, $"Reviewer {request.GroupKey} ({call}) could not run: {ex.Message}");
        }
        finally
        {
            // GitHub #162: a first reviewer that ends (or fails) before any answer lets the others start.
            run.Lead?.End();
            slot?.Dispose();
            if (directory is not null && repoPath is not null)
            {
                using var cleanup = new CancellationTokenSource(CleanupBudget);
                await ReviewPackageFolders.RemoveAsync(_checkout, packages, cleanup.Token);
                await _checkout.RemoveAsync(repoPath, directory, cleanup.Token);
                TryDelete(directory);
            }
        }
    }

    /// <summary>GitHub #279: the characters a request sends: the system text, the first message and every turn replayed with its results.</summary>
    private static int RequestChars(ApiPrompt prompt, IReadOnlyList<ReviewApiTurn> turns) =>
        prompt.System.Length + prompt.Text.Length
        + turns.Sum(turn => turn.AssistantMessageJson.Length + turn.Results.Sum(result => result.Content.Length));

    /// <summary>What the loop ended with: the answer (or the partial output of a capped call), the cap, the totals and the transcript.</summary>
    internal sealed record LoopOutcome(string Text, ReviewCallCap? Cap, Totals Totals, string Transcript, string Status);

    /// <summary>
    /// The conversation: one call, then while the tool loop is on and the model asks for tools, Antiphon runs them and calls again.
    /// Before another turn, the per-call caps are checked on the running totals (turns, input tokens, cost); the wall-time cap (and
    /// the reviewer timeout) cancels a call in flight. A capped loop ends with the latest text the model wrote.
    /// </summary>
    private async Task<LoopOutcome> LoopAsync(ReviewAgentRequest request, IReviewApiModel client, ReviewApiEndpoint endpoint, ApiPrompt prompt,
        ReviewApiTools? tools, ReviewCallLimits caps, TimeSpan timeout, ArtifactTarget? target, Run run, IReadOnlyDictionary<string, string>? headers,
        CancellationToken stopping)
    {
        var totals = new Totals();
        var turns = new List<ReviewApiTurn>();
        var transcript = new StringBuilder();
        var started = Stopwatch.GetTimestamp();
        var byMinutes = caps.MaxMinutes is { } maxMinutes && TimeSpan.FromMinutes(maxMinutes) < timeout;
        using var callStop = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        callStop.CancelAfter(byMinutes ? TimeSpan.FromMinutes(caps.MaxMinutes!.Value) : timeout);
        // GitHub #279: from here a superseding push stops the loop through this source, as a cap would.
        lock (run)
            run.CallStop = callStop;
        var latest = "";
        string? limit = null;
        // GitHub #279: the characters of the request in flight, for estimating a turn the stop cut short; 0 between calls.
        var inFlightChars = 0;
        try
        {
            while (true)
            {
                var call = new ReviewApiRequest(endpoint, prompt.System, prompt.Segments, tools is null ? [] : ReviewApiTools.Definitions, turns.ToList())
                {
                    Headers = headers,
                };
                callStop.Token.ThrowIfCancellationRequested();
                inFlightChars = RequestChars(prompt, turns);
                var response = await CallAsync(client, call, totals.Turns, target, callStop.Token);
                inFlightChars = 0;
                totals.Add(response);
                run.Lead?.FirstOutput(request);
                if (response.Text.Length > 0)
                    latest = response.Text;
                transcript.Append(TranscriptLine(response)).Append('\n');
                if (tools is null || response.ToolCalls.Count == 0 || response.StopReason == "max_tokens")
                    return new(response.Text, null, totals, transcript.ToString(), "completed");

                // GitHub #164: no further turn past a cap.
                if (caps.MaxTurns is { } maxTurns && totals.Turns >= maxTurns)
                    limit = ReviewCallLimits.Turns;
                else if (caps.MaxInputTokens is { } maxInput && totals.Input > maxInput)
                    limit = ReviewCallLimits.InputTokens;
                else if (caps.MaxCostUsd is { } maxCost && totals.Cost > maxCost)
                    limit = ReviewCallLimits.CostUsd;
                if (limit is not null)
                    break;

                var results = response.ToolCalls.Select(tools.Execute).ToList();
                totals.ToolCalls += results.Count;
                foreach (var toolCall in response.ToolCalls)
                    totals.Tools[toolCall.Name] = totals.Tools.GetValueOrDefault(toolCall.Name) + 1;
                transcript.Append(ResultsLine(results)).Append('\n');
                turns.Add(new ReviewApiTurn(response.AssistantMessageJson, results));
            }
        }
        catch (OperationCanceledException) when (callStop.IsCancellationRequested && !stopping.IsCancellationRequested)
        {
            string? stopped;
            lock (run)
                stopped = run.StopLimit;
            if (stopped is not null)
            {
                limit = stopped;
                // GitHub #279: the request in flight was sent, so the provider read it: its input is estimated, flagged as such.
                if (inFlightChars > 0)
                    totals.AddInFlight(endpoint, CliReviewAgentRunner.EstimatedTokens(inFlightChars));
            }
            else if (!byMinutes)
                throw new ReviewAgentRunnerException($"Reviewer {request.GroupKey} ({endpoint.Dialect} {endpoint.Model}) did not finish within " +
                    $"{timeout.TotalMinutes:0} minutes (Review:Agents:TimeoutMinutes); it was stopped.");
            else
                limit = ReviewCallLimits.Minutes;
        }
        finally
        {
            lock (run)
                run.CallStop = null;
        }

        var cap = new ReviewCallCap(limit!, caps.Reached(limit!))
        {
            Turns = totals.Turns,
            InputTokens = totals.Input,
            CostUsd = totals.Cost,
            Minutes = Math.Round(Stopwatch.GetElapsedTime(started).TotalMinutes, 2),
        };
        return new(latest, cap, totals, transcript.ToString(), "capped");
    }

    /// <summary>One model call, with its own record (GitHub #171) on the reviewer's artifact attempt when artifacts are kept.</summary>
    private async Task<ReviewApiResponse> CallAsync(IReviewApiModel client, ReviewApiRequest call, int sequence, ArtifactTarget? target,
        CancellationToken ct)
    {
        var callId = Guid.NewGuid();
        var capture = new ReviewModelCallCapture { CallId = callId, ArtifactLocation = target?.Location };
        var previous = ReviewModelCallCapture.Slot.Value;
        ReviewModelCallCapture.Slot.Value = capture;
        var started = Stopwatch.GetTimestamp();
        var startedAt = _time.GetUtcNow().UtcDateTime;
        ReviewApiResponse? response = null;
        Exception? failure = null;
        var status = "completed";
        try
        {
            response = await client.SendAsync(call, ct);
            return response;
        }
        catch (Exception ex)
        {
            failure = ex;
            status = ex is OperationCanceledException ? "cancelled" : ex is CompletionProviderException { Kind: DecisionFailureKind.Timeout } ? "timed_out" : "failed";
            throw;
        }
        finally
        {
            ReviewModelCallCapture.Slot.Value = previous;
            if (target is { } kept)
            {
                var endpoint = call.Endpoint;
                try
                {
                    await ReviewModelCallRecords.WriteAsync(kept.Store, kept.Location, kept.Attempt, kept.Exclude, capture,
                        new ReviewModelCallRecordInput(callId, sequence, "reviewer", endpoint.Provider, nameof(ReviewTransport.Http), endpoint.Model,
                            null, null, startedAt, Stopwatch.GetElapsedTime(started), status,
                            response is null ? null : new CompletionResult(response.Text, response.Usage, response.CostUsd, "actual",
                                new DecisionServedBy(endpoint.Provider, nameof(ReviewTransport.Http), response.ResolvedModel ?? endpoint.Model)),
                            failure?.Message, failure, null));
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    _logger.LogWarning("Review artifacts: the record of reviewer call {CallId} was not written ({ErrorType})", callId, ex.GetType().Name);
                }
            }
        }
    }

    /// <summary>Where the reviewer's artifacts go (its node execution, the next attempt number), with the prompt written; null when none are kept.</summary>
    private async Task<ArtifactTarget?> TargetAsync(ReviewAgentRequest request, ApiPrompt prompt, CancellationToken ct)
    {
        var location = request.ArtifactLocation;
        if (location is null && request.NodeExecutionId is { } id && request.NodeStartedAt is { } date)
            location = new(request.RunId, id, request.Iteration, date);
        if (_artifacts is not { Enabled: true } store || location is not { } at)
            return null;
        try
        {
            var lastRetained = (await store.ListAsync(at, ct)).Select(part => part.Attempt).DefaultIfEmpty().Max();
            var attempt = Math.Max(request.Attempt, lastRetained + 1);
            await ReviewPromptArtifacts.WriteAsync(store, at, attempt, prompt.Text, CliReviewAgentRunner.PromptSpans(request, prompt.Text, prompt.PackStart),
                _excludePullRequestText, null, ct);
            return new ArtifactTarget(store, at, attempt, _excludePullRequestText);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OutOfMemoryException)
        {
            _logger.LogWarning("Could not prepare artifacts for review execution {ExecutionId}: {ErrorType}", at.ExecutionId, ex.GetType().Name);
            return null;
        }
    }

    /// <summary>The reviewer's transcript (its tool calls, which the read columns count) and its output, as the cli transport keeps them.</summary>
    private async Task WriteOutputAsync(ArtifactTarget? target, ReviewApiEndpoint endpoint, LoopOutcome outcome, ReviewToolLoopChoice? toolLoop)
    {
        if (target is not { } kept)
            return;
        try
        {
            if (!kept.Exclude && outcome.Transcript.Length > 0)
                await kept.Store.WriteAsync(kept.Location, kept.Attempt, ReviewArtifactParts.Transcript, outcome.Transcript, CancellationToken.None);
            var totals = outcome.Totals;
            var metadata = $"Provider: {endpoint.Provider}\nTransport: Http\nDialect: {endpoint.Dialect}\nModel: {totals.ResolvedModel ?? endpoint.Model}\n" +
                (toolLoop is null ? "" : $"Tool loop: {toolLoop.Describe()}\n") +
                $"Turns: {totals.Turns}\nTool calls: {totals.ToolCalls}\nTokens: {totals.Input} in, {totals.Output} out ({totals.Thinking} thinking)\n" +
                $"Prompt cache: {totals.CacheRead} read, {totals.CacheWrite} written, {totals.Input - totals.CacheRead - totals.CacheWrite} uncached\n" +
                $"Cost USD: {totals.Cost} ({totals.CostSource})\nStatus: {outcome.Status}" + (outcome.Cap is { } cap ? $"\nCapped: {cap.Describe()}" : "");
            var text = kept.Exclude ? metadata : $"{metadata}\n\nParsed answer:\n{outcome.Text}";
            await kept.Store.WriteAsync(kept.Location, kept.Attempt, kept.Exclude ? ReviewArtifactParts.OutputMetadata : "output", Redactor.Redact(text),
                CancellationToken.None);
            await ReviewModelCallArtifacts.RecordRetainedAsync(kept.Store, kept.Location, kept.Attempt, kept.Exclude, "reviewer", endpoint.Provider,
                nameof(ReviewTransport.Http), totals.ResolvedModel ?? endpoint.Model, outcome.Status);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning("Review artifacts: the api reviewer's output for execution {ExecutionId} was not written ({ErrorType})",
                kept.Location.ExecutionId, ex.GetType().Name);
        }
    }

    /// <summary>The turn as a Claude-style transcript line (text and <c>tool_use</c> blocks), which <see cref="ReviewTranscriptReads"/> reads.</summary>
    internal static string TranscriptLine(ReviewApiResponse response)
    {
        var content = new JsonArray();
        if (response.Text.Length > 0)
            content.Add(new JsonObject { ["type"] = "text", ["text"] = response.Text });
        foreach (var call in response.ToolCalls)
        {
            JsonNode? input;
            try
            {
                input = JsonNode.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
            }
            catch (System.Text.Json.JsonException)
            {
                input = new JsonObject { ["raw"] = call.ArgumentsJson };
            }

            content.Add(new JsonObject { ["type"] = "tool_use", ["id"] = call.Id, ["name"] = call.Name, ["input"] = input });
        }

        return new JsonObject
        {
            ["type"] = "assistant",
            ["message"] = new JsonObject { ["model"] = response.ResolvedModel, ["content"] = content },
        }.ToJsonString();
    }

    private static string ResultsLine(IReadOnlyList<ReviewApiToolResult> results) => new JsonObject
    {
        ["type"] = "user",
        ["message"] = new JsonObject
        {
            ["content"] = new JsonArray(results.Select(r => (JsonNode)new JsonObject
            {
                ["type"] = "tool_result",
                ["tool_use_id"] = r.CallId,
                ["is_error"] = r.IsError,
                ["content"] = r.Content,
            }).ToArray()),
        },
    }.ToJsonString();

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
    }

    private static string Safe(string key)
    {
        var safe = new string(key.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray());
        return safe.Length <= 40 ? safe : safe[..40];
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

    /// <summary>Where one reviewer's artifacts are kept.</summary>
    private sealed record ArtifactTarget(IReviewArtifactStore Store, ReviewArtifactLocation Location, int Attempt, bool Exclude);

    /// <summary>The running totals of one reviewer's calls.</summary>
    internal sealed class Totals
    {
        public int Turns { get; private set; }
        public int ToolCalls { get; set; }

        /// <summary>GitHub #201: <see cref="ToolCalls"/> by tool name.</summary>
        public SortedDictionary<string, int> Tools { get; } = new(StringComparer.Ordinal);
        public long Input { get; private set; }
        public long Output { get; private set; }
        public long CacheRead { get; private set; }
        public long CacheWrite { get; private set; }
        public long Thinking { get; private set; }
        public decimal Cost { get; private set; }
        public string? CostSource { get; private set; }
        public string? ResolvedModel { get; private set; }

        /// <summary>GitHub #162 follow-up: the first response's usage (the first turn against the prompt cache).</summary>
        public DecisionUsage? First { get; private set; }

        /// <summary>The response usage of the latest turn, whose cached prefix the next request reads again.</summary>
        public DecisionUsage? Last { get; private set; }

        /// <summary>
        /// GitHub #279: a turn the stop cut short, as <paramref name="inputTokens"/> estimated from its request: the prefix the latest turn
        /// read from or wrote to the provider's cache counts as read again, the rest as fresh. Priced at the endpoint's price table, else
        /// at the rate the finished turns paid; the totals' cost is then flagged <c>estimate</c>.
        /// </summary>
        public void AddInFlight(ReviewApiEndpoint endpoint, long inputTokens)
        {
            var cached = Math.Min(inputTokens, (Last?.CacheReadTokens ?? 0) + (Last?.CacheWriteTokens ?? 0));
            var turn = new DecisionUsage(inputTokens, 0) { CacheReadTokens = cached };
            var cost = endpoint.InputPricePerMillionUsd > 0 || endpoint.OutputPricePerMillionUsd > 0
                ? endpoint.Price(turn)
                : Cost > 0 && Weight(Input - CacheRead - CacheWrite, CacheRead, CacheWrite, Output) is var weight and > 0
                    ? Cost * Weight(inputTokens - cached, cached, 0, 0) / weight
                    : 0m;
            Input += inputTokens;
            CacheRead += cached;
            Cost += Math.Round(cost, 6, MidpointRounding.AwayFromZero);
            CostSource = ReviewModelPricing.Estimate;
        }

        private static decimal Weight(long fresh, long read, long write, long output) => fresh + 1.25m * write + 0.1m * read + 5m * output;

        public void Add(ReviewApiResponse response)
        {
            Last = response.Usage;
            First ??= response.Usage;
            Turns++;
            Input += response.Usage.InputTokens;
            Output += response.Usage.OutputTokens;
            CacheRead += response.Usage.CacheReadTokens;
            CacheWrite += response.Usage.CacheWriteTokens;
            Thinking += response.Usage.ThinkingTokens;
            Cost += response.CostUsd;
            CostSource = ReviewModelPricing.Combine(CostSource, response.CostSource);
            ResolvedModel = response.ResolvedModel ?? ResolvedModel;
        }
    }

    private sealed class Run(string id, string model)
    {
        public string Id { get; } = id;
        public string Model { get; } = model;
        public ReviewPrefixWarmups.Gate? Lead { get; set; }
        public DateTime? StartedAt { get; set; }
        public Task? Work { get; set; }
        public string? Text { get; set; }
        public ReviewAgentUsage? Usage { get; set; }
        public string? Error { get; set; }
        public DateTimeOffset? FinishedAt { get; set; }
        public ReviewCallCap? Cap { get; set; }

        /// <summary>GitHub #173 follow-up: the call's tool loop or single shot and why.</summary>
        public ReviewToolLoopChoice? ToolLoop { get; set; }

        /// <summary>GitHub #279: a superseding push stopped the call (its poll never completes), or the walk took its result.</summary>
        public bool Stopped { get; set; }
        public bool Taken { get; set; }

        /// <summary>GitHub #279: why the loop was stopped from outside (<see cref="ReviewCallLimits.Superseded"/>); null otherwise.</summary>
        public string? StopLimit { get; set; }

        /// <summary>GitHub #279: cancels the call before its model calls; <see cref="CallStop"/> stops them once they run.</summary>
        public CancellationTokenSource? Abandon { get; set; }
        public CancellationTokenSource? CallStop { get; set; }
        public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
