using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Flows;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.AfterMerge;

/// <summary>GitHub #239: health watches, rollbacks, promotion decisions, the screens' views and Needs me items.</summary>
public sealed partial class AfterMergeService
{
    public const int MaxEvidence = 20;

    // ---- health ---------------------------------------------------------------------------------------------------------------------

    private async Task StartWatchAsync(DeployEnvironment env, Deployment d, CancellationToken ct)
    {
        if (d.IsRollback || AfterMergeFacts.HealthOf(env) is not { } health || await store.WatchForDeploymentAsync(d.Id, ct) is not null)
            return;
        foreach (var older in (await store.WatchesAsync([HealthWatch.Watching], [], ct)).Where(w => w.EnvironmentId == env.Id))
        {
            older.State = HealthWatch.Stopped;
            older.UpdatedAt = Now;
            await store.SaveWatchAsync(older, false, ct);
        }

        await store.SaveWatchAsync(new HealthWatch
        {
            Id = Guid.NewGuid(), DeploymentId = d.Id, EnvironmentId = env.Id, Host = env.Host, Repo = env.Repo, Url = health.Url,
            ExpectStatus = health.Status, ExpectText = health.Contains, Until = Now.AddMinutes(Math.Max(1, health.WindowMinutes)),
            State = HealthWatch.Watching, CreatedAt = Now, UpdatedAt = Now,
        }, true, ct);
    }

    /// <summary>Probes every watched deployment that is due; a regression proposes a rollback (D10), a quiet window ends healthy.</summary>
    public async Task<int> ProbeAsync(bool force, CancellationToken ct)
    {
        var interval = TimeSpan.FromSeconds(Math.Max(5, Options.HealthProbeSeconds));
        var count = 0;
        foreach (var watch in await store.WatchesAsync([HealthWatch.Watching], [], ct))
        {
            if (!force && watch.LastAt is { } last && Now - last < interval)
                continue;
            var result = await probe.ProbeAsync(watch.Url, watch.ExpectStatus, watch.ExpectText, ct);
            count++;
            watch.Probes++;
            watch.LastAt = Now;
            watch.LastStatus = result.Status;
            watch.LastError = Cap(result.Error, 500);
            if (result.Healthy)
                watch.FailuresInRow = 0;
            else
            {
                watch.Failures++;
                watch.FailuresInRow++;
                var evidence = Evidence(watch);
                evidence.Add(new HealthEvidenceDto(Now, result.Status, Cap(result.Error, 500)));
                watch.EvidenceJson = JsonSerializer.Serialize(evidence.TakeLast(MaxEvidence), AfterMergeFacts.Json);
            }

            if (watch.FailuresInRow >= Math.Max(1, Options.FailuresToRegress))
                await RegressAsync(watch, ct);
            else if (Now >= watch.Until)
                watch.State = HealthWatch.Healthy;
            watch.UpdatedAt = Now;
            await store.SaveWatchAsync(watch, false, ct);
        }

        return count;
    }

    private async Task RegressAsync(HealthWatch watch, CancellationToken ct)
    {
        watch.State = HealthWatch.Regressed;
        watch.RegressedAt = Now;
        var env = await store.EnvironmentAsync(watch.EnvironmentId, ct);
        var deployment = await store.DeploymentAsync(watch.DeploymentId, ct);
        if (env is null || deployment is null)
            return;
        var previous = await store.LastGoodAsync(env.Id, deployment.CreatedAt, deployment.Id, ct);
        watch.PreviousDeploymentId = previous?.Id;
        // Proposed, never run: a person confirms the rollback (D10).
        watch.RollbackState = env.Rollback == "propose" && previous is not null ? HealthWatch.RollbackProposed : null;
        logger.LogWarning("Health of {Repo} {Environment} regressed after {Sha}: {Error} ({Rows} failed probes in a row); rollback {State}",
            env.Repo, env.Key, deployment.Sha, watch.LastError, watch.FailuresInRow, watch.RollbackState ?? "not proposed");
    }

    private static List<HealthEvidenceDto> Evidence(HealthWatch watch) =>
        JsonSerializer.Deserialize<List<HealthEvidenceDto>>(watch.EvidenceJson, AfterMergeFacts.Json) ?? [];

    // ---- rollbacks ------------------------------------------------------------------------------------------------------------------

    private async Task<List<ShippedChange>> ShippedWithAsync(Guid deploymentId, CancellationToken ct)
    {
        var reaches = await store.ReachesForDeploymentAsync(deploymentId, ct);
        return reaches.Count == 0 ? [] : await store.ShippedByIdsAsync(reaches.Select(r => r.ShippedChangeId).Distinct().ToList(), ct);
    }

    private static bool IsApprover(StoredPromote? promote, ReviewViewer viewer) =>
        promote is not null && !string.IsNullOrWhiteSpace(viewer.Login)
        && (promote.Users.Contains(viewer.Login, StringComparer.OrdinalIgnoreCase)
            || promote.Teams.Any(team => viewer.Teams.Any(mine => FlowService.SameTeam(mine, team))));

    /// <summary>Authors of the changes the deployment shipped, the environment's approvers and operators may roll back.</summary>
    private async Task<bool> MayRollBackAsync(DeployEnvironment env, HealthWatch watch, ReviewViewer viewer, bool isOperator, CancellationToken ct) =>
        isOperator || IsApprover(AfterMergeFacts.PromoteOf(env), viewer)
        || (await ShippedWithAsync(watch.DeploymentId, ct)).Any(c => string.Equals(c.Author, viewer.Login, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// GitHub #239 (D10): one click runs the proposed rollback: the environment's rollback command (or its deploy command) at the previous
    /// good release, run by Antiphon; a CI environment without one gets a requested rollback that its next deployment of that SHA completes.
    /// </summary>
    public async Task<RollbackResultDto> ConfirmRollbackAsync(Guid watchId, RollbackDecisionRequest request, ReviewViewer viewer, bool isOperator,
        CancellationToken ct)
    {
        var watch = await store.WatchAsync(watchId, ct) ?? throw new NotFoundException("Health watch", watchId);
        var env = await store.EnvironmentAsync(watch.EnvironmentId, ct) ?? throw new NotFoundException("Environment", watch.EnvironmentId);
        if (!await MayRollBackAsync(env, watch, viewer, isOperator, ct))
            throw new ForbiddenException("Only the authors of the shipped changes, the environment's approvers or an operator can roll back.",
                "rollback_not_allowed");
        if (watch.RollbackState != HealthWatch.RollbackProposed || watch.PreviousDeploymentId is not Guid previousId)
            throw new ConflictException(watch.RollbackState is null
                ? "No rollback was proposed for this deployment (no earlier good release, or the environment does not propose rollbacks)."
                : $"The rollback is already {watch.RollbackState}.", "rollback_not_proposed");
        var previous = await store.DeploymentAsync(previousId, ct) ?? throw new NotFoundException("Deployment", previousId);
        var note = $"rollback to {AfterMergeFacts.Release(previous.Sha, previous.Release)} confirmed by {viewer.Login}"
            + (request.Note is { Length: > 0 } n ? $": {Cap(n.Trim(), 500)}" : "");
        Deployment rollback;
        string message;
        if (env.Deployer == DeployEnvironment.DeployerAntiphon || env.RollbackCommand is { Length: > 0 })
        {
            rollback = (await QueueDeployAsync(env, previous.Sha, previous.Release, null, note, true, watch.DeploymentId, ct))!;
            rollback.StartedBy = viewer.Login;
            await store.SaveDeploymentAsync(rollback, false, ct);
            message = $"Rolling {env.Label} back to {AfterMergeFacts.Release(previous.Sha, previous.Release)}.";
        }
        else
        {
            rollback = new Deployment
            {
                Id = Guid.NewGuid(), EnvironmentId = env.Id, Host = env.Host, Repo = env.Repo, Sha = previous.Sha, Release = previous.Release,
                Status = Deployment.Requested, Deployer = DeployEnvironment.DeployerCi, Source = Deployment.FromAntiphon, StartedBy = viewer.Login,
                Note = Cap(note, 2000), IsRollback = true, RollbackOfId = watch.DeploymentId, CreatedAt = Now,
            };
            await store.SaveDeploymentAsync(rollback, true, ct);
            message = $"Rollback requested: {env.Label} has no rollback command, so redeploy {AfterMergeFacts.Release(previous.Sha, previous.Release)} "
                + "with CI; its deployment completes the rollback.";
        }

        watch.RollbackState = HealthWatch.RollbackRunning;
        watch.RollbackBy = viewer.Login;
        watch.RollbackDeploymentId = rollback.Id;
        watch.UpdatedAt = Now;
        await store.SaveWatchAsync(watch, false, ct);
        logger.LogWarning("Rollback of {Repo} {Environment} to {Sha} confirmed by {Login}", env.Repo, env.Key, previous.Sha, viewer.Login);
        return new RollbackResultDto(watch.Id, watch.RollbackState, ToDto(rollback, env), message);
    }

    public async Task<HealthWatchDto> DismissRollbackAsync(Guid watchId, RollbackDecisionRequest request, ReviewViewer viewer, bool isOperator,
        CancellationToken ct)
    {
        var watch = await store.WatchAsync(watchId, ct) ?? throw new NotFoundException("Health watch", watchId);
        var env = await store.EnvironmentAsync(watch.EnvironmentId, ct) ?? throw new NotFoundException("Environment", watch.EnvironmentId);
        if (!await MayRollBackAsync(env, watch, viewer, isOperator, ct))
            throw new ForbiddenException("Only the authors of the shipped changes, the environment's approvers or an operator can dismiss this.",
                "rollback_not_allowed");
        if (watch.State != HealthWatch.Regressed || watch.RollbackState is HealthWatch.RollbackRunning or HealthWatch.RollbackDone)
            throw new ConflictException("Nothing to dismiss: the deployment has not regressed, or its rollback already ran.", "rollback_not_open");
        watch.RollbackState = HealthWatch.RollbackDismissed;
        watch.RollbackBy = viewer.Login;
        watch.LastError = Cap(request.Note is { Length: > 0 } n ? $"dismissed by {viewer.Login}: {n.Trim()}" : watch.LastError, 500);
        watch.UpdatedAt = Now;
        await store.SaveWatchAsync(watch, false, ct);
        return await ToDtoAsync(watch, ct);
    }

    private async Task<(HealthWatch Watch, Deployment Requested)?> RequestedRollbackAsync(DeployEnvironment env, string sha, CancellationToken ct)
    {
        foreach (var watch in (await store.WatchesAsync([], [HealthWatch.RollbackRunning], ct)).Where(w => w.EnvironmentId == env.Id))
            if (watch.RollbackDeploymentId is Guid id && await store.DeploymentAsync(id, ct) is { Status: Deployment.Requested } requested && requested.Sha == sha)
                return (watch, requested);
        return null;
    }

    // ---- promotions -----------------------------------------------------------------------------------------------------------------

    private async Task<List<PromotionCheckDto>> ChecksAsync(string repo, string sha, IEnumerable<string> names, CancellationToken ct)
    {
        var runs = await store.TestRunsForShaAsync(repo, sha, ct);
        return names.Select(name => runs.Where(r => string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase)).MaxBy(r => r.CreatedAt) is { } run
                ? new PromotionCheckDto(name, run.Status, run.Id, run.Url)
                : new PromotionCheckDto(name, "missing", null, null))
            .ToList();
    }

    /// <summary>GitHub #239: an approver approves (checks passed, soak over) or rejects a promotion.</summary>
    public async Task<PromotionDto> DecidePromotionAsync(Guid id, DecidePromotionRequest request, ReviewViewer viewer, CancellationToken ct)
    {
        var promotion = await store.PromotionAsync(id, ct) ?? throw new NotFoundException("Promotion", id);
        var env = await store.EnvironmentAsync(promotion.EnvironmentId, ct) ?? throw new NotFoundException("Environment", promotion.EnvironmentId);
        var promote = AfterMergeFacts.PromoteOf(env);
        if (!IsApprover(promote, viewer))
            throw new ForbiddenException($"Only {string.Join(", ", promote?.Approvers ?? [])} can promote to {env.Label}.", "promotion_not_approver");
        if (promotion.State != Promotion.Waiting)
            throw new ConflictException($"The promotion is already {promotion.State}.", "promotion_decided");
        var decision = request.Decision?.Trim().ToLowerInvariant();
        if (decision is not ("approve" or "reject"))
            throw new ValidationException("decision", "decision must be approve or reject.");
        promotion.Note = Cap(request.Note?.Trim(), 2000);
        if (decision == "approve")
        {
            var dto = await ToDtoAsync(promotion, env, ct);
            if (!dto.Ready)
                throw new ConflictException($"Not ready to promote: {dto.NotReadyReason}", "promotion_not_ready");
            promotion.State = Promotion.Approved;
            if (env.Deployer == DeployEnvironment.DeployerAntiphon)
            {
                var deployment = await QueueDeployAsync(env, promotion.Sha, promotion.Release, promotion.Id, $"promoted by {viewer.Login}", false, null, ct);
                promotion.State = Promotion.Deploying;
                promotion.DeploymentId = deployment?.Id;
            }
        }
        else
            promotion.State = Promotion.Rejected;

        promotion.DecidedBy = viewer.Login;
        promotion.DecidedAt = Now;
        await store.SavePromotionAsync(promotion, false, ct);
        logger.LogInformation("Promotion of {Repo} {Sha} to {Environment} {Decision} by {Login}", env.Repo, promotion.Sha, env.Key, promotion.State,
            viewer.Login);
        await RestripEnvironmentAsync(env, ct);
        if (await store.EnvironmentAsync(promotion.FromEnvironmentId, ct) is { } from)
            await RestripEnvironmentAsync(from, ct);
        return await ToDtoAsync(promotion, env, ct);
    }

    /// <summary>GitHub #239: what a CI deploy job asks before deploying a SHA to an environment.</summary>
    public async Task<PromotionGateDto> GateAsync(string repo, string environment, string sha, ReviewHost? host, CancellationToken ct)
    {
        var name = Required(environment, "environment", 100);
        var env = await store.EnvironmentByNameAsync(host ?? ReviewHost.GitHub, Required(repo, "repo", 300), name, ct)
            ?? throw new NotFoundException("Environment", name);
        var commit = Sha(sha);
        var promote = AfterMergeFacts.PromoteOf(env);
        if (promote is null)
            return new PromotionGateDto(env.Repo, env.Key, commit, false, true, null, [], true, null);
        var promotion = await store.PromotionForAsync(env.Id, commit, ct);
        var checks = await ChecksAsync(env.Repo, commit, promote.Checks, ct);
        var approved = promotion?.State is Promotion.Approved or Promotion.Deploying or Promotion.Done;
        return new PromotionGateDto(env.Repo, env.Key, commit, true, approved, promotion?.State, checks,
            promotion?.SoakUntil is not { } until || until <= Now, promotion?.DecidedBy);
    }

    // ---- views ----------------------------------------------------------------------------------------------------------------------

    public async Task<EnvironmentsViewDto> EnvironmentsAsync(string? repo, CancellationToken ct)
    {
        var all = await store.EnvironmentsAsync(null, ct);
        var repos = all.Select(e => e.Repo).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
        var shown = all.Where(e => repo is not { Length: > 0 } || string.Equals(e.Repo, repo, StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => e.Repo, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.Declared ? 0 : 1).ThenBy(e => e.Order).ThenBy(e => e.Key);
        var list = new List<EnvironmentDto>();
        foreach (var env in shown)
            list.Add(await ToDtoAsync(env, ct));
        return new EnvironmentsViewDto(repo, repos, list);
    }

    public async Task<EnvironmentHistoryDto> EnvironmentHistoryAsync(Guid id, CancellationToken ct)
    {
        var env = await store.EnvironmentAsync(id, ct) ?? throw new NotFoundException("Environment", id);
        var promotions = new List<PromotionDto>();
        foreach (var promotion in (await store.PromotionsAsync(env.Repo, [], ct)).Where(p => p.EnvironmentId == env.Id).Take(50))
            promotions.Add(await ToDtoAsync(promotion, env, ct));
        return new EnvironmentHistoryDto(await ToDtoAsync(env, ct), (await store.DeploymentsAsync(env.Id, 50, ct)).Select(d => ToDto(d, env)).ToList(),
            (await store.TestRunsAsync(env.Id, 50, ct)).Select(ToDto).ToList(), promotions);
    }

    /// <summary>GitHub #239: a deployment as a release: the changes that arrived with it, their strips, checks, health and the deck's refs.</summary>
    public async Task<ReleaseDto> ReleaseAsync(Guid deploymentId, CancellationToken ct)
    {
        var deployment = await store.DeploymentAsync(deploymentId, ct) ?? throw new NotFoundException("Deployment", deploymentId);
        var env = await store.EnvironmentAsync(deployment.EnvironmentId, ct) ?? throw new NotFoundException("Environment", deployment.EnvironmentId);
        var previous = await store.LastGoodAsync(env.Id, deployment.CreatedAt, deployment.Id, ct);
        var reaches = await store.ReachesForDeploymentAsync(deployment.Id, ct);
        var shipped = reaches.Count == 0 ? [] : await store.ShippedByIdsAsync(reaches.Select(r => r.ShippedChangeId).ToList(), ct);
        var changes = new List<ReleaseChangeDto>();
        Guid? deckRun = null;
        foreach (var change in shipped.OrderBy(c => c.MergedAt ?? c.CreatedAt))
        {
            var reach = reaches.First(r => r.ShippedChangeId == change.Id);
            FlowStripDto? strip = null;
            string? url = null;
            if (await flowStore.ForPrAsync(change.Repo, change.PrNumber, ct) is { } row)
            {
                strip = await flows.StripAsync(row, save: false, ct);
                url = row.Url;
            }
            deckRun ??= (await flowStore.RunStateAsync(change.Repo, change.PrNumber, ct))?.RunId;
            changes.Add(new ReleaseChangeDto(change.Repo, change.PrNumber, change.Title, change.Author, change.MergeSha, change.MergedAt, reach.State,
                $"/changes?repo={Uri.EscapeDataString(change.Repo)}&pr={change.PrNumber}", strip, url));
        }

        var watch = await store.WatchForDeploymentAsync(deployment.Id, ct);
        var promotion = await store.PromotionForAsync(env.Id, deployment.Sha, ct);
        return new ReleaseDto(ToDto(deployment, env), await ToDtoAsync(env, ct), previous is null ? null : ToDto(previous, env), changes,
            (await store.TestRunsForShaAsync(env.Repo, deployment.Sha, ct)).Select(ToDto).ToList(), watch is null ? null : await ToDtoAsync(watch, ct),
            promotion is null ? null : await ToDtoAsync(promotion, env, ct), deckRun, previous?.Sha, deployment.Sha);
    }

    private async Task<string> ReleaseLinkAsync(string repo, string sha, CancellationToken ct) =>
        (await store.DeploymentsForShaAsync(repo, sha, ct)).FirstOrDefault() is { } d ? $"/releases/{d.Id:D}" : $"/?repo={Uri.EscapeDataString(repo)}";

    // ---- Needs me (D13) -------------------------------------------------------------------------------------------------------------

    public async Task<List<NeedsMeItemDto>> NeedsMeAsync(ReviewViewer viewer, bool isOperator, CancellationToken ct)
    {
        var items = new List<NeedsMeItemDto>();
        if (!Options.Enabled || string.IsNullOrWhiteSpace(viewer.Login))
            return items;
        var envs = (await store.EnvironmentsAsync(null, ct)).ToDictionary(e => e.Id);
        var since = Now - TimeSpan.FromDays(Math.Max(1, Options.NoticeDays));

        foreach (var promotion in await store.PromotionsAsync(null, [Promotion.Waiting], ct))
        {
            if (!envs.TryGetValue(promotion.EnvironmentId, out var env) || !IsApprover(AfterMergeFacts.PromoteOf(env), viewer))
                continue;
            var dto = await ToDtoAsync(promotion, env, ct);
            var link = await ReleaseLinkAsync(env.Repo, promotion.Sha, ct);
            var release = AfterMergeFacts.Release(promotion.Sha, promotion.Release);
            var checks = dto.Checks.Count == 0 ? "no required checks" : $"checks {dto.Checks.Count(c => c.State == TestRun.Passed)}/{dto.Checks.Count} passed";
            var soak = dto.SoakUntil is { } until ? dto.Soaked ? "soak done" : $"soak until {until:HH:mm} UTC" : "no soak";
            var approve = new NeedsMeActionDto("promote-approve", "Promote", "POST", $"/api/promotions/{promotion.Id:D}/decide",
                Body: new Dictionary<string, object?> { ["decision"] = "approve" });
            var reject = new NeedsMeActionDto("promote-reject", "Reject", "POST", $"/api/promotions/{promotion.Id:D}/decide", NeedsText: true,
                Body: new Dictionary<string, object?> { ["decision"] = "reject" }, TextField: "note");
            var open = new NeedsMeActionDto("open", "Open release", null, link);
            items.Add(new NeedsMeItemDto($"promote:{promotion.Id:D}", "After merge", NeedsMeKind.Promote,
                $"Promote {release} to {env.Label}", $"{checks}; {soak}{(dto.Ready ? "" : $" ({dto.NotReadyReason})")}", link, promotion.CreatedAt,
                null, env.Repo, AfterMergeFacts.PromoteOf(env)!.Teams.FirstOrDefault(), null, "me", dto.Ready ? approve : open, [open, approve, reject]));
        }

        foreach (var watch in await store.WatchesAsync([HealthWatch.Regressed], [], ct))
        {
            if (watch.RegressedAt < since || watch.RollbackState is HealthWatch.RollbackDismissed or HealthWatch.RollbackDone
                || !envs.TryGetValue(watch.EnvironmentId, out var env))
                continue;
            var promote = AfterMergeFacts.PromoteOf(env);
            var authors = (await ShippedWithAsync(watch.DeploymentId, ct)).Select(c => c.Author).OfType<string>().ToList();
            var mine = authors.Contains(viewer.Login, StringComparer.OrdinalIgnoreCase) || IsApprover(promote, viewer)
                || (isOperator && authors.Count == 0 && promote is null);
            if (!mine)
                continue;
            var deployment = await store.DeploymentAsync(watch.DeploymentId, ct);
            var previous = watch.PreviousDeploymentId is Guid pid ? await store.DeploymentAsync(pid, ct) : null;
            var link = $"/releases/{watch.DeploymentId:D}";
            var open = new NeedsMeActionDto("open", "Open release", null, link);
            var dismiss = new NeedsMeActionDto("rollback-dismiss", "Dismiss", "POST", $"/api/rollbacks/{watch.Id:D}/dismiss", NeedsText: true,
                Body: new Dictionary<string, object?>(), TextField: "note");
            var actions = new List<NeedsMeActionDto> { open };
            NeedsMeActionDto primary = open;
            if (watch.RollbackState == HealthWatch.RollbackProposed && previous is not null)
            {
                primary = new NeedsMeActionDto("rollback-confirm", $"Roll back to {AfterMergeFacts.Release(previous.Sha, previous.Release)}", "POST",
                    $"/api/rollbacks/{watch.Id:D}/confirm", Body: new Dictionary<string, object?>());
                actions.Add(primary);
            }

            if (watch.RollbackState != HealthWatch.RollbackRunning)
                actions.Add(dismiss);
            var state = watch.RollbackState == HealthWatch.RollbackRunning ? $"rollback running (by {watch.RollbackBy})"
                : watch.RollbackState == HealthWatch.RollbackFailed ? "the rollback failed"
                : previous is null ? "no earlier good release to roll back to" : $"previous good release {AfterMergeFacts.Release(previous.Sha, previous.Release)}";
            items.Add(new NeedsMeItemDto($"rollback:{watch.Id:D}", "After merge", NeedsMeKind.Rollback,
                $"{env.Label} health regressed after {(deployment is null ? "a deploy" : AfterMergeFacts.Release(deployment.Sha, deployment.Release))}",
                $"{watch.FailuresInRow} failed probes in a row: {watch.LastError}; {state}", link, watch.RegressedAt ?? watch.UpdatedAt, "overdue", env.Repo,
                promote?.Teams.FirstOrDefault(), authors.FirstOrDefault(), "me", primary, actions));
        }

        var reaches = await store.UnseenReachesAsync([ChangeReach.Deployed, ChangeReach.Failed, ChangeReach.RolledBack], since, ct);
        var changesById = reaches.Count == 0 ? [] : (await store.ShippedByIdsAsync(reaches.Select(r => r.ShippedChangeId).Distinct().ToList(), ct))
            .ToDictionary(c => c.Id);
        foreach (var reach in reaches)
        {
            if (!changesById.TryGetValue(reach.ShippedChangeId, out var change) || !envs.TryGetValue(reach.EnvironmentId, out var env)
                || !string.Equals(change.Author, viewer.Login, StringComparison.OrdinalIgnoreCase))
                continue;
            var link = reach.DeploymentId is Guid did ? $"/releases/{did:D}" : $"/changes?repo={Uri.EscapeDataString(change.Repo)}&pr={change.PrNumber}";
            var open = new NeedsMeActionDto("open", reach.DeploymentId is null ? "Open change" : "Open release", null, link);
            var seen = new NeedsMeActionDto("reach-seen", "Got it", "POST", $"/api/after-merge/reaches/{reach.Id:D}/seen", Body: new Dictionary<string, object?>());
            if (reach.State == ChangeReach.Deployed)
            {
                if (!env.Production)
                    continue;
                items.Add(new NeedsMeItemDto($"shipped:{reach.Id:D}", "After merge", NeedsMeKind.Shipped, change.Title,
                    $"#{change.PrNumber} reached {env.Label} in {AfterMergeFacts.Short(reach.Sha)}", link, reach.At, null, change.Repo, null, change.Author, "me",
                    seen, [seen, open]));
                continue;
            }

            var fix = new NeedsMeActionDto("reach-fix", "Send agent to fix", "POST", $"/api/after-merge/reaches/{reach.Id:D}/send-to-fix",
                Body: new Dictionary<string, object?>());
            var dismiss = seen with { Label = "Dismiss" };
            items.Add(new NeedsMeItemDto($"failure:{reach.Id:D}", "After merge", NeedsMeKind.Failure, change.Title,
                $"{env.Label}: {reach.Detail ?? AfterMergeFacts.DetailOf(env, reach)}", link, reach.UpdatedAt, "overdue", change.Repo, null, change.Author, "me",
                fix, [fix, open, dismiss]));
        }

        return items;
    }

    private async Task<(ChangeReach Reach, ShippedChange Change)> ReachForViewerAsync(Guid id, ReviewViewer viewer, bool isOperator, CancellationToken ct)
    {
        var reach = await store.ReachAsync(id, ct) ?? throw new NotFoundException("Change reach", id);
        var change = (await store.ShippedByIdsAsync([reach.ShippedChangeId], ct)).FirstOrDefault()
            ?? throw new NotFoundException("Shipped change", reach.ShippedChangeId);
        if (!isOperator && !string.Equals(change.Author, viewer.Login, StringComparison.OrdinalIgnoreCase))
            throw new ForbiddenException("Only the change's author (or an operator) can do this.", "reach_not_author");
        return (reach, change);
    }

    public async Task MarkSeenAsync(Guid id, ReviewViewer viewer, bool isOperator, CancellationToken ct)
    {
        var (reach, _) = await ReachForViewerAsync(id, viewer, isOperator, ct);
        reach.SeenAt = Now;
        await store.SaveReachAsync(reach, false, ct);
    }

    /// <summary>GitHub #239 (D13): a failure on a merged change goes to an agent as a follow-up pull request.</summary>
    public async Task<SendToFixResultDto> SendToFixAsync(Guid id, ReviewViewer viewer, bool isOperator, CancellationToken ct)
    {
        var (reach, change) = await ReachForViewerAsync(id, viewer, isOperator, ct);
        if (reach.State is not (ChangeReach.Failed or ChangeReach.RolledBack))
            throw new ConflictException("Nothing failed for this change here.", "reach_not_failed");
        var env = await store.EnvironmentAsync(reach.EnvironmentId, ct) ?? throw new NotFoundException("Environment", reach.EnvironmentId);
        var run = await flowStore.RunStateAsync(change.Repo, change.PrNumber, ct)
            ?? throw new ConflictException("The change has no review run to send the fix from.", "reach_no_run");
        var body = new System.Text.StringBuilder();
        body.AppendLine($"What failed: {env.Label} ({env.Key}): {reach.Detail ?? AfterMergeFacts.DetailOf(env, reach)}.");
        if (reach.TestRunId is Guid testId && await store.TestRunAsync(testId, ct) is { } test)
        {
            body.AppendLine($"Test run {test.Name} at {test.Sha}: {test.Status}, {test.PassedCount} passed, {test.FailedCount} failed{(test.Url is { } u ? $", {u}" : "")}.");
            if (test.Summary is { Length: > 0 } summary)
                body.AppendLine().AppendLine(summary);
        }
        else if (reach.DeploymentId is Guid deployId && await store.DeploymentAsync(deployId, ct) is { } deployment)
        {
            body.AppendLine($"Deployment of {deployment.Sha}: {deployment.Status}{(deployment.Note is { } note ? $" ({note})" : "")}{(deployment.LogUrl is { } log ? $", log {log}" : "")}.");
            if (deployment.Log is { Length: > 0 } tail)
                body.AppendLine().AppendLine("Last lines of the deploy log:").AppendLine("```").AppendLine(tail).AppendLine("```");
        }

        var result = await changes.SendFollowUpAsync(run.RunId, "A check failed after merge", body.ToString(),
            $"Fix after merge: #{change.PrNumber} in {env.Label}", viewer.Login, $"after-merge failure in {env.Key}", change.MergeSha, ct);
        reach.SeenAt = Now;
        await store.SaveReachAsync(reach, false, ct);
        return result;
    }

    // ---- DTOs -----------------------------------------------------------------------------------------------------------------------

    internal static DeploymentDto ToDto(Deployment d, DeployEnvironment env) => new(d.Id, d.EnvironmentId, env.Key, d.Repo, d.Sha, d.Release, d.Status,
        d.Deployer, d.Source, d.StartedBy, d.Url, d.LogUrl, d.Note, d.IsRollback, d.RollbackOfId, d.CreatedAt, d.StartedAt, d.FinishedAt, d.Log);

    internal static TestRunDto ToDto(TestRun t) => new(t.Id, t.EnvironmentId, t.Repo, t.Name, t.Sha, t.Release, t.Status, t.PassedCount, t.FailedCount,
        t.SkippedCount, t.Url, t.Source, t.Summary, t.StartedAt, t.FinishedAt, t.CreatedAt);

    private async Task<HealthWatchDto> ToDtoAsync(HealthWatch w, CancellationToken ct)
    {
        var previous = w.PreviousDeploymentId is Guid id ? await store.DeploymentAsync(id, ct) : null;
        return new HealthWatchDto(w.Id, w.DeploymentId, w.Url, w.ExpectStatus, w.ExpectText, w.Until, w.State, w.Probes, w.Failures, w.FailuresInRow,
            w.LastAt, w.LastStatus, w.LastError, Evidence(w), w.PreviousDeploymentId, previous?.Sha, previous?.Release, w.RollbackState, w.RollbackBy,
            w.RollbackDeploymentId, w.RegressedAt);
    }

    private async Task<PromotionDto> ToDtoAsync(Promotion p, DeployEnvironment env, CancellationToken ct)
    {
        var from = await store.EnvironmentAsync(p.FromEnvironmentId, ct);
        var checks = await ChecksAsync(p.Repo, p.Sha, AfterMergeFacts.ListOf(p.ChecksJson), ct);
        var soaked = p.SoakUntil is not { } until || until <= Now;
        var waitingOn = checks.Where(c => c.State != TestRun.Passed).Select(c => $"{c.Name} is {c.State}").ToList();
        if (!soaked)
            waitingOn.Add($"soaking until {p.SoakUntil:yyyy-MM-dd HH:mm} UTC");
        return new PromotionDto(p.Id, p.EnvironmentId, env.Key, p.FromEnvironmentId, from?.Key ?? "", p.Repo, p.Sha, p.Release, p.State, checks, p.SoakUntil,
            soaked, waitingOn.Count == 0, waitingOn.Count == 0 ? null : string.Join("; ", waitingOn), (AfterMergeFacts.PromoteOf(env)?.Approvers ?? []).ToList(),
            p.DecidedBy, p.Note, p.CreatedAt, p.DecidedAt, p.DeploymentId);
    }

    private async Task<EnvironmentDto> ToDtoAsync(DeployEnvironment env, CancellationToken ct)
    {
        var deployments = env.Kind == DeployEnvironment.KindDeploy ? await store.DeploymentsAsync(env.Id, 20, ct) : [];
        var current = deployments.FirstOrDefault(d => d.Status == Deployment.Succeeded);
        var latest = deployments.FirstOrDefault();
        var test = (await store.TestRunsAsync(env.Id, 1, ct)).FirstOrDefault();
        var watch = current is null ? null : await store.WatchForDeploymentAsync(current.Id, ct);
        var pending = (await store.PromotionsAsync(env.Repo, [Promotion.Waiting, Promotion.Approved, Promotion.Deploying], ct))
            .Where(p => p.EnvironmentId == env.Id).MaxBy(p => p.CreatedAt);
        var promote = AfterMergeFacts.PromoteOf(env);
        return new EnvironmentDto(env.Id, env.Repo, env.Key, env.Label, env.Kind, env.Deployer, env.Source, env.Url, env.Profile,
            AfterMergeFacts.ListOf(env.ChecksJson), env.SoakMinutes, env.Production, env.Declared, promote is not null, (promote?.Approvers ?? []).ToList(),
            promote?.Checks ?? [], env.Rollback == "propose", AfterMergeFacts.HealthOf(env)?.Url, env.Order,
            current is null ? null : ToDto(current, env), latest is null ? null : ToDto(latest, env), test is null ? null : ToDto(test),
            watch is null ? null : await ToDtoAsync(watch, ct), pending is null ? null : await ToDtoAsync(pending, env, ct));
    }
}
