using Antiphon.Server.Application.Review.Decisions;
using System.Text;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Abf;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// The reviewer agents (design 4.7) as delegate tasks. A first call maps the subject's repo to an
/// Antiphon project (<c>Review:Agents:Repos</c>, else the project's <c>GitRepositoryUrl</c> or
/// <c>LocalRepositoryPath</c>), makes the head reachable in that project's checkout (a GitHub PR head
/// is fetched from <c>refs/pull/&lt;n&gt;/head</c>), creates one read-only Review task in a fresh worktree
/// cut at the head SHA with the group's tier level, and returns <see cref="ReviewAgentStatus.Pending"/>
/// with the task id as the handle. The executor parks the reviewer node and polls on later passes:
/// a running task stays Pending, a succeeded one completes with its final report, and a failed,
/// cancelled, blocked or timed-out one throws <see cref="ReviewAgentRunnerException"/>, which fails the
/// node with the reason. The executor never waits on a task.
/// </summary>
public sealed class DelegationReviewAgentRunner(
    IDelegationReviewAgentRunnerStore store,
    IReviewTaskGateway tasks,
    IOptions<ReviewAgentSettings> settings,
    TimeProvider time,
    ILogger<DelegationReviewAgentRunner> logger,
    IOptions<ReviewTracePropagationSettings>? propagation = null,
    IReviewArtifactStore? artifacts = null,
    IOptions<ReviewArtifactSettings>? artifactSettings = null) : IReviewAgentRunner
{
    /// <summary>The task goal limit (<c>AgentTaskService</c>).</summary>
    public const int MaxGoalChars = 20_000;

    public const string NoProjectPrefix = "No Antiphon project maps";

    /// <summary>GitHub #157: the key a credential profile's <c>Providers</c> entry uses for delegated reviewers.</summary>
    public const string CredentialProvider = "delegation";

    /// <summary>GitHub #157: why the current credential profile cannot start a delegated reviewer, or null.</summary>
    public static string? CredentialProblem()
    {
        if (ReviewCredentialScope.Current is not { } scope)
            return null;
        // GitHub #159: a stored credential refuses the delegation provider (its value never leaves the server).
        if (scope.RefusalFor(CredentialProvider) is { } refusal)
            return refusal;
        var credential = scope.For(CredentialProvider);
        return credential.ApiKey is not null && string.IsNullOrWhiteSpace(credential.SecretRef)
            ? $"credential profile '{scope.Profile}' names its key by ApiKeyConfigKey or ApiKeyFile only; a delegated reviewer's launch overlay carries a key "
                + "by stored key name, so set SecretRef (Review:Credentials:Profiles:<name>:SecretRef, or its Providers:delegation entry)."
            : null;
    }

    /// <summary>
    /// GitHub #368: the head made reachable in the project checkout the delegated reviewers run in. A repo with no project or checkout
    /// says nothing here: each reviewer reports that itself, as before.
    /// </summary>
    public async Task<string?> TryReachHeadAsync(ReviewAgentRequest probe, CancellationToken ct)
    {
        string repoPath;
        try
        {
            (_, repoPath) = await ResolveProjectAsync(probe, settings.Value, ct);
        }
        catch (ReviewAgentRunnerException)
        {
            return null;
        }

        try
        {
            await tasks.EnsureHeadAsync(repoPath, probe.Host, probe.PrNumber, probe.HeadSha, ct);
            return null;
        }
        catch (ReviewAgentRunnerException ex)
        {
            return ex.Message;
        }
    }

    public async Task<ReviewAgentResult> RunAsync(ReviewAgentRequest request, CancellationToken ct)
    {
        if (request.Handle is { Length: > 0 } handle)
            return await PollAsync(request, handle, ct);

        if (request.NodeExecutionId is not { } nodeId)
            throw new ReviewAgentRunnerException("A delegated reviewer requires a persisted workflow node.");
        var expectedTaskId = ReviewPackTaskIdentity.ForAttempt(request.RunId, request.Iteration, request.GroupKey, nodeId, request.Attempt);
        if (await tasks.ReadAsync(expectedTaskId, ct) is not null)
            return ReviewAgentResult.Pending(expectedTaskId.ToString("D"));

        var options = settings.Value;
        // GitHub #157: a credential profile past its spend cap starts no reviewer; one whose key the overlay cannot carry by name
        // (no SecretRef) is refused rather than run on the seat's own budget.
        if (CredentialProblem() is { } credentialProblem)
            throw new ReviewAgentRunnerException($"Reviewer {request.GroupKey} was not started: {credentialProblem}");
        var (project, repoPath) = await ResolveProjectAsync(request, options, ct);
        await tasks.EnsureHeadAsync(repoPath, request.Host, request.PrNumber, request.HeadSha, ct);
        var rendered = FormatBrief(request, options, inlineLimit: null, hasCheckout: true);
        var create = BuildCreateRequest(request, options, rendered.Text, rendered.FetchPack, propagation?.Value);
        Guid taskId;
        try
        {
            var binding = new ReviewPackTaskBinding(request.RunId, request.Iteration, request.GroupKey, nodeId, request.Attempt);
            taskId = await tasks.CreatePackReviewerAsync(create, project.Id, repoPath, expectedTaskId, binding, ct);
        }
        catch (WorkspaceAdmissionBusyException)
        {
            return ReviewAgentResult.Retry();
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or ReviewAgentRunnerException))
        {
            throw new ReviewAgentRunnerException($"The reviewer task for group {request.GroupKey} could not be created in project " +
                $"'{project.Name}' ({repoPath}): {ex.Message}");
        }

        if (artifacts is { Enabled: true } && request.ArtifactLocation is { } location)
        {
            var exclude = artifactSettings?.Value.ExcludePullRequestText == true;
            await ReviewPromptArtifacts.WriteAsync(artifacts, location, request.Attempt, rendered.Text,
                CliReviewAgentRunner.PromptSpans(request, rendered.Text, rendered.PackStart), exclude, null, ct);
            if (rendered.FetchPack)
                await ReviewPromptArtifacts.WriteAsync(artifacts, location, request.Attempt, request.Pack,
                    request.PackSpans ?? [new("unknown-context", 0, request.Pack.Length)], exclude, null, ct, ReviewArtifactParts.Pack);
        }

        logger.LogInformation("Review run {RunId} reviewer {Group}: dispatched task {TaskId} ({Kind} {Level}) at {HeadSha}",
            request.RunId, request.GroupKey, taskId, create.AgentKind, create.ModelLevel, request.HeadSha);
        return ReviewAgentResult.Pending(taskId.ToString("D"));
    }

    /// <summary>
    /// The task to create: Worker, the configured role (Review), a fresh worktree cut at the head SHA,
    /// never committed on settle, the kind and the level of the group's tier, the configured runner.
    /// GitHub #129: with <c>Review:Trace:Propagation</c> on, the launch overlay also carries <c>TRACEPARENT</c> for the
    /// reviewer's <c>invoke_agent</c> span (and, for a Claude Code seat with <c>CliTelemetry</c>, its own trace export).
    /// Like any overlay it makes the task launch a fresh process. Off or null, the request is exactly what it was before.
    /// </summary>
    public static CreateAgentTaskRequest BuildCreateRequest(ReviewAgentRequest request, ReviewAgentSettings options,
        ReviewTracePropagationSettings? propagation = null)
    {
        var (brief, fetchPack, _) = FormatBrief(request, options, inlineLimit: null, hasCheckout: true);
        return BuildCreateRequest(request, options, brief, fetchPack, propagation);
    }

    private static CreateAgentTaskRequest BuildCreateRequest(ReviewAgentRequest request, ReviewAgentSettings options,
        string brief, bool fetchPack, ReviewTracePropagationSettings? propagation)
    {
        var launchEnv = fetchPack ? new Dictionary<string, string> { ["REVIEW_PACK_ACCESS"] = "task-token" } : null;
        // GitHub #143: a CLI profile the group's checks chose picks the agent kind; the tier picks the level, falling back up the tiers.
        var kind = options.KindFor(request.ModelProfile);
        if (ReviewTracePropagation.ForDelegate(propagation, request.RunId, request.NodeExecutionId,
                claudeCode: kind == AgentKind.ClaudeCode) is { } trace)
        {
            launchEnv ??= new Dictionary<string, string>();
            foreach (var (name, value) in trace)
                launchEnv[name] = value;
        }

        // GitHub #157: the step's credential profile, as a {{key:NAME}} placeholder the launch resolves; the value is never stored.
        if (ReviewCredentialScope.Current is { } credentials)
        {
            var credential = credentials.For(CredentialProvider);
            foreach (var (name, value) in ReviewCredentialEnvironment.For(kind == AgentKind.Codex ? ReviewCliProfiles.CodexName : ReviewCliProfiles.ClaudeCodeName,
                credential, credentials.HeadersFor(CredentialProvider), placeholder: true))
            {
                launchEnv ??= new Dictionary<string, string>();
                launchEnv[name] = value;
            }
        }
        return new CreateAgentTaskRequest(
            Goal: brief,
            Title: Title(request),
            Kind: AgentTaskKind.Worker,
            Role: options.Role,
            ModelLevel: options.LevelFor(request.Tier),
            AgentKind: kind,
            Workspace: WorkspaceMode.Worktree,
            // A warm process would retain the previous task's token. A launch environment
            // override requires a fresh process and carries no credential itself.
            LaunchEnvOverride: launchEnv,
            ExpectedMinutes: Math.Clamp(options.ExpectedMinutes, 1, 1440),
            AutoContinue: false,
            CommitOnSettle: "Never",
            RunnerId: string.IsNullOrWhiteSpace(options.Runner) ? null : options.Runner.Trim(),
            WorktreeBaseRequestedRef: request.HeadSha);
    }

    private async Task<ReviewAgentResult> PollAsync(ReviewAgentRequest request, string handle, CancellationToken ct)
    {
        if (!Guid.TryParse(handle, out var taskId))
            throw new ReviewAgentRunnerException($"Reviewer handle '{handle}' is not an agent task id.");
        var task = await tasks.ReadAsync(taskId, ct)
            ?? throw new ReviewAgentRunnerException($"Reviewer task {Short(taskId)} no longer exists.");

        if (task.IsFinished && artifacts is { Enabled: true } && request.ArtifactLocation is { } location)
        {
            var exclude = artifactSettings?.Value.ExcludePullRequestText == true;
            var metadata = $"Status: {task.Status}\nTokens: {task.InputTokens} in, {task.OutputTokens} out\nCost USD: {task.CostUsd}";
            var output = exclude ? metadata : $"{metadata}\n\nReport:\n{task.ReportText()}\n\nError:\n{task.FailureReason}";
            await artifacts.WriteAsync(location, request.Attempt, exclude ? ReviewArtifactParts.OutputMetadata : "output",
                ReviewPromptArtifacts.Redact(output), ct);
            var usage = Usage(task);
            await ReviewModelCallArtifacts.RecordRetainedAsync(artifacts, location, request.Attempt, exclude,
                "reviewer", usage.Provider, "Seat", usage.Model, task.Status.ToString().ToLowerInvariant(), taskId);
        }

        switch (task.Status)
        {
            case AgentTaskStatus.Succeeded:
            {
                var text = task.ReportText();
                if (string.IsNullOrWhiteSpace(text))
                    throw new ReviewAgentRunnerException($"Reviewer task {Short(taskId)} succeeded with no report.");
                return ReviewAgentResult.Completed(text, Usage(task));
            }
            case AgentTaskStatus.Failed:
                throw new ReviewAgentRunnerException($"Reviewer task {Short(taskId)} failed: {task.FailureReason ?? "no reason recorded"}");
            case AgentTaskStatus.Canceled:
                throw new ReviewAgentRunnerException($"Reviewer task {Short(taskId)} was cancelled{(task.FailureReason is { } why ? $": {why}" : "")}.");
            case AgentTaskStatus.Blocked:
                await tasks.CancelAsync(taskId, "The review engine takes no questions from a reviewer.", ct);
                throw new ReviewAgentRunnerException($"Reviewer task {Short(taskId)} asked a question instead of answering: {Excerpt(task.Result)}");
        }

        var limit = TimeSpan.FromMinutes(Math.Max(1, settings.Value.TimeoutMinutes));
        var age = time.GetUtcNow().UtcDateTime - task.CreatedAt;
        if (age > limit)
        {
            await tasks.CancelAsync(taskId, $"The review engine timed this reviewer out after {limit.TotalMinutes:0} minutes.", ct);
            throw new ReviewAgentRunnerException(
                $"Reviewer task {Short(taskId)} did not finish within {limit.TotalMinutes:0} minutes (Review:Agents:TimeoutMinutes); it was cancelled.");
        }

        return ReviewAgentResult.Pending(handle);
    }

    /// <summary>
    /// GitHub #279: a push superseded the round, and the review engine has already retired the delegate task (cancelled it and
    /// stopped its session). What the task recorded is its usage; a task a session took that recorded nothing is estimated from its
    /// prompt's length, flagged <c>estimate</c>, since the prompt was sent. Null for an unknown handle or a task no session took.
    /// </summary>
    public async Task<ReviewAgentUsage?> StopAsync(string handle, CancellationToken ct)
    {
        if (!Guid.TryParse(handle, out var taskId) || await tasks.ReadAsync(taskId, ct) is not { } task)
            return null;
        if (task.InputTokens > 0 || task.OutputTokens > 0 || task.CostUsd > 0)
            return Usage(task);
        if (task.DispatchedAt is null || task.PromptChars <= 0)
            return null;
        return Usage(task) with
        {
            InputTokens = CliReviewAgentRunner.EstimatedTokens(task.PromptChars),
            CostSource = ReviewModelPricing.Estimate,
        };
    }

    /// <summary>A seat's cost is api-equivalent (D-20).</summary>
    private static ReviewAgentUsage Usage(ReviewTaskState task) => new(
        $"delegate-{task.Kind}".ToLowerInvariant(),
        task.Model ?? $"{task.Kind} {task.Level}",
        ReviewTransport.Seat,
        task.InputTokens,
        task.OutputTokens,
        task.CostUsd,
        "api-equivalent");

    /// <summary>
    /// The project and checkout for <paramref name="request"/>'s repo: an explicit
    /// <c>Review:Agents:Repos</c> row, else the one live project whose <c>GitRepositoryUrl</c> names the
    /// repo (GitHub) or whose <c>LocalRepositoryPath</c> is the subject's path (local git).
    /// </summary>
    public async Task<(Project Project, string RepoPath)> ResolveProjectAsync(ReviewAgentRequest request, ReviewAgentSettings options,
        CancellationToken ct)
    {
        var row = options.FindRepo(request.Repo);
        Project? project = null;
        if (row?.ProjectId is { } id)
        {
            project = await store.FindProjectAsync(id, ct)
                ?? throw new ReviewAgentRunnerException($"Review:Agents:Repos maps {request.Repo} to project {id}, which does not exist.");
        }
        else
        {
            var live = await store.ListLiveProjectsAsync(ct);
            if (row?.Project is { Length: > 0 } name)
            {
                project = live.SingleOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
                    ?? throw new ReviewAgentRunnerException($"Review:Agents:Repos maps {request.Repo} to project '{name}', which does not exist.");
            }
            else
            {
                var matches = live.Where(p => RepoUrlNames(p.GitRepositoryUrl, request.Repo)
                        || (request.Host == ReviewHost.Local && SamePath(p.LocalRepositoryPath, request.LocalPath)))
                    .ToList();
                if (matches.Count > 1)
                    throw new ReviewAgentRunnerException($"{matches.Count} Antiphon projects map {request.Repo} " +
                        $"({string.Join(", ", matches.Select(p => p.Name))}); name one in Review:Agents:Repos.");
                project = matches.SingleOrDefault();
            }
        }

        if (project is null)
            throw new ReviewAgentRunnerException($"{NoProjectPrefix} {request.Repo}: set a project's GitRepositoryUrl (or LocalRepositoryPath " +
                "for local git), or add a Review:Agents:Repos row, so its reviewers have a checkout to run in.");
        var repoPath = row?.LocalPath is { Length: > 0 } configured ? configured
            : project.LocalRepositoryPath is { Length: > 0 } local ? local
            : request.Host == ReviewHost.Local ? request.LocalPath : null;
        if (string.IsNullOrWhiteSpace(repoPath))
            throw new ReviewAgentRunnerException($"Project '{project.Name}' has no LocalRepositoryPath for {request.Repo}'s reviewers " +
                "(or set LocalPath on its Review:Agents:Repos row).");
        return (project, repoPath);
    }

    /// <summary>True when <paramref name="url"/> (https, ssh or scp form, with or without <c>.git</c>) ends in <paramref name="repo"/>.</summary>
    public static bool RepoUrlNames(string? url, string repo)
    {
        if (string.IsNullOrWhiteSpace(url))
            return false;
        var text = url.Trim().TrimEnd('/');
        if (text.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            text = text[..^4];
        var parts = text.Replace('\\', '/').Replace(':', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 && string.Equals($"{parts[^2]}/{parts[^1]}", repo.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static bool SamePath(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b))
            return false;
        try
        {
            return string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static string Title(ReviewAgentRequest request)
    {
        var subject = request.PrNumber is { } n ? $"{request.Repo}#{n}" : request.Repo;
        var title = $"Review {subject} {request.GroupKey} at {Short(request.HeadSha)}";
        return title.Length <= 200 ? title : title[..200];
    }

    /// <summary>
    /// The reviewer's brief: what to review and at which head, that it is read-only, the pack (inline
    /// when it fits, else where to read it), the assigned checks and the review-findings/1.0 contract.
    /// <paramref name="inlineLimit"/> overrides the inline bound (<c>InlinePackMaxChars</c> capped by the
    /// task goal limit): the one-shot CLI passes <see cref="int.MaxValue"/> to always inline the pack.
    /// With <paramref name="hasCheckout"/> false the reviewer is told it has the pack alone.
    /// GitHub #162: everything ahead of the pack is the same for every reviewer group of an iteration (no group key, attempt,
    /// checks or pack hash), so with the pack's shared prefix it forms one byte-identical prompt prefix the provider can cache;
    /// the group, attempt, assigned checks and pack hash follow the pack.
    /// </summary>
    public static string Brief(ReviewAgentRequest request, ReviewAgentSettings options, int? inlineLimit = null, bool hasCheckout = true)
        => FormatBrief(request, options, inlineLimit, hasCheckout).Text;

    internal static (string Text, bool FetchPack, int? PackStart) FormatBrief(ReviewAgentRequest request, ReviewAgentSettings options,
        int? inlineLimit, bool hasCheckout)
    {
        var hash = request.PackHash[..Math.Min(12, request.PackHash.Length)];
        // GitHub #162: the per-group part, after the pack.
        var group = new StringBuilder()
            .AppendLine()
            .Append("You are reviewer group ").Append(request.GroupKey).Append(" (attempt ").Append(request.Attempt).Append(", context pack hash ")
            .Append(hash).AppendLine(").")
            .Append("Assigned checks (each gets one row in the checks record): ").AppendLine(string.Join(", ", request.AssignedChecks))
            .ToString();
        // GitHub #176: the brief ahead of the pack is built from named sections the layers can patch (BriefPatches); unpatched, the
        // sections are the same text, byte for byte.
        var text = new StringBuilder(BriefDocument(request, hasCheckout).Render());

        var limit = inlineLimit ?? Math.Min(Math.Max(0, options.InlinePackMaxChars), MaxGoalChars - text.Length - group.Length - 200);
        var fetchPack = request.Pack.Length > limit;
        int? packStart = null;
        if (!fetchPack)
        {
            text.AppendLine("--- context pack ---");
            packStart = text.ToString().ReplaceLineEndings("\n").Length;
            text.AppendLine(request.Pack.TrimEnd())
                .AppendLine("--- end of context pack ---");
        }
        else
        {
            var path = $"/api/review-runs/{request.RunId:D}/packs/{request.Iteration}/{Uri.EscapeDataString(request.GroupKey)}";
            var safeGroup = new string(request.GroupKey.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray());
            var file = $"antiphon-review-pack-{request.RunId:N}-{request.Iteration}-{safeGroup}.md";
            text.Append("The context pack is ").Append(request.Pack.Length).Append(" characters (hash ")
                .Append(hash)
                .AppendLine("). Save it to a temporary file outside the worktree, then read that file in full:")
                .AppendLine("Use this task's launch credential from ANTIPHON_TASK_TOKEN as the X-Antiphon-Task-Token header.")
                .Append("  PowerShell: Invoke-RestMethod -MaximumRedirection 0 -Headers @{'X-Antiphon-Task-Token'=$env:ANTIPHON_TASK_TOKEN} \"$env:ANTIPHON_API").Append(path)
                .Append("\" | Set-Content -Encoding utf8 (Join-Path ([IO.Path]::GetTempPath()) '").Append(file).AppendLine("')")
                .Append("  bash: (set +x; printf 'X-Antiphon-Task-Token: %s\\n' \"$ANTIPHON_TASK_TOKEN\") | curl -fsS --header @- \"$ANTIPHON_API")
                .Append(path).Append("\" -o \"${TMPDIR:-/tmp}/").Append(file).AppendLine("\"");
        }

        text.Append(group);
        return (text.ToString().ReplaceLineEndings("\n"), fetchPack, packStart);
    }

    /// <summary>
    /// GitHub #176: the brief ahead of the pack as anchored sections (<see cref="Layers.ReviewBriefAnchors"/>): <c>task</c> (locked),
    /// <c>read-only</c>, <c>how-to-review</c>, the empty insertion points <c>do-not-flag</c> and <c>severity-rubric</c>, and
    /// <c>answer-format</c> (locked), with the request's <see cref="ReviewAgentRequest.BriefPatches"/> applied in layer order.
    /// </summary>
    internal static Layers.ReviewPromptDocument BriefDocument(ReviewAgentRequest request, bool hasCheckout)
    {
        var document = new Layers.ReviewPromptDocument(BriefSections(request, hasCheckout)
            .Select(s => Layers.ReviewPromptSection.Of(s.Anchor, "", false, s.Text, Layers.ReviewPromptAnchors.BuiltIn)).ToList());
        if (request.BriefPatches is not { Count: > 0 } patches)
            return document;
        var resolution = new Layers.ReviewPromptResolution(Layers.ReviewPromptTargets.ReviewerBrief, Layers.ReviewPromptPatchSet.Of(patches));
        resolution.Add(Layers.ReviewPromptAnchors.BuiltIn, document);
        resolution.ApplyRemaining();
        return resolution.Documents[0].Doc;
    }

    /// <summary>GitHub #176: the built-in brief with a neutral request: the upstream the layers' brief patches are checked and hashed against.</summary>
    internal static Layers.ReviewPromptDocument CanonicalBrief() =>
        BriefDocument(new ReviewAgentRequest(Guid.Empty, 0, 0, "", "", "", [], "", null, "", 0), hasCheckout: true);

    private static IReadOnlyList<(string Anchor, string Text)> BriefSections(ReviewAgentRequest request, bool hasCheckout)
    {
        var subject = request.PrNumber is { } n ? $"{request.Repo} PR #{n}" : request.Repo;
        return
        [
            (Layers.ReviewBriefAnchors.Task, new StringBuilder()
                .Append("Review ").Append(subject).Append(" at ").Append(request.HeadSha).Append(" for the Antiphon review engine (run ")
                .Append(request.RunId.ToString("D")).Append(", iteration ").Append(request.Iteration).Append(", round ").Append(request.Round)
                .AppendLine(").")
                .AppendLine().ToString()),
            (Layers.ReviewBriefAnchors.ReadOnly, new StringBuilder()
                .AppendLine(hasCheckout
                    ? "This is a read-only code review. Your worktree is checked out at the reviewed head. Do not edit, commit or push,"
                    : "This is a read-only code review. No checkout of the repository is available: your folder is empty and the context pack below is all you have. Do not edit, commit or push,")
                .AppendLine("do not build or run tests, and do not delegate. The pipeline review rules about checkpoints, review evidence and")
                .AppendLine("landing do not apply to this task: its only output is the review-findings document described below.")
                .AppendLine().ToString()),
            (Layers.ReviewBriefAnchors.HowToReview, new StringBuilder()
                .AppendLine("Read the context pack: the PR, the diff, the outstanding findings, and your group's checks with their prompts.")
                .AppendLine(hasCheckout
                    ? "Open any file in the worktree you need, and list each one you read beyond the pack in the context record."
                    : "Review from the pack alone and leave the context record out; mark a check unverified when it needs code the pack does not show.")
                .AppendLine("Anchor each finding on one line copied verbatim from the file at the reviewed head. Do not re-report the")
                .AppendLine("outstanding findings the pack lists. Your reviewer group and its assigned checks follow the context pack.")
                .AppendLine().ToString()),
            // Empty insertion points: a layer appends its "do not flag" rules or its severity rubric here.
            (Layers.ReviewBriefAnchors.DoNotFlag, ""),
            (Layers.ReviewBriefAnchors.SeverityRubric, ""),
            // GitHub #154: no built-in threat model; a repo's trust context, when configured, is in the pack's reviewer instructions.
            (Layers.ReviewBriefAnchors.AnswerFormat, new StringBuilder()
                .AppendLine("Your final message must contain the answer:")
                .AppendLine(AbfTemplates.ReviewFindings)
                .AppendLine("After `=== end` you may add the usual report ending; nothing before the document is read.")
                .AppendLine().ToString()),
        ];
    }

    private static string Excerpt(string? text) =>
        string.IsNullOrWhiteSpace(text) ? "(no text)" : text.Trim().Length <= 300 ? text.Trim() : text.Trim()[..300] + "…";

    private static string Short(Guid id) => id.ToString("N")[..8];

    private static string Short(string sha) => sha.Length <= 12 ? sha : sha[..12];
}
