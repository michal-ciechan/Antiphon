using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Flows;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.AfterMerge;

/// <summary>GitHub #239: what one sweep did.</summary>
public sealed record AfterMergeSweepResult(int Environments, int Shipped, int Polled, int Reached, int Promotions, int Deploys, int Probes);

/// <summary>
/// GitHub #239 (team home phase 5; D8, D9, D10, D13): what happens after merge, per repo, from the flows' environment stages.
/// <list type="bullet">
/// <item>Environments are read from the flows at each repo's default branch.</item>
/// <item>A merged change becomes a <see cref="ShippedChange"/> with its merge commit; a deployment or lane run whose SHA contains that
/// commit is the change's reach in that environment, which its strip, "reached production" and "a check failed on my change" use.</item>
/// <item>CI environments record what CI did (GitHub Deployments polled or by webhook, or the API); Antiphon environments run the flow's
/// command on the runner, when promoted or, without a gate, as soon as the previous environment passes.</item>
/// <item>A release that passed in one environment opens a promotion into the next gated one: approvers, required checks, soak.</item>
/// <item>A watched deployment whose health fails enough probes in a row proposes a rollback to the previous good release; a person
/// confirms it. Antiphon never rolls back by itself.</item>
/// </list>
/// </summary>
public sealed partial class AfterMergeService(
    IAfterMergeStore store,
    IFlowStore flowStore,
    IChangeStore changeStore,
    FlowCatalog catalog,
    FlowService flows,
    ChangeService changes,
    CodeHostRouter router,
    IDeployRunner runner,
    IHealthProbe probe,
    AfterMergeSignal signal,
    IOptionsMonitor<TeamHomeSettings> settings,
    TimeProvider time,
    ILogger<AfterMergeService> logger)
{
    private static readonly ConcurrentDictionary<string, DateTime> LastSync = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<Guid, DateTime> LastPoll = new();
    private static readonly ConcurrentDictionary<string, bool> ContainsCache = new(StringComparer.OrdinalIgnoreCase);

    private AfterMergeSettings Options => settings.CurrentValue.AfterMerge;
    private DateTime Now => time.GetUtcNow().UtcDateTime;
    private DateTime Lookback => Now - TimeSpan.FromDays(Math.Max(1, Options.LookbackDays));

    /// <summary>One pass: sync environments, ship merged changes, poll CI, work out reaches and promotions, deploy, probe health.</summary>
    public async Task<AfterMergeSweepResult> SweepAsync(bool force, CancellationToken ct)
    {
        if (!Options.Enabled)
            return new(0, 0, 0, 0, 0, 0, 0);
        await store.FailInterruptedDeploysAsync(Now - TimeSpan.FromMinutes(Math.Max(1, Options.DeployTimeoutMinutes) + 5), Now, ct);
        var synced = await SyncEnvironmentsAsync(force, ct);
        var shipped = await ShipAsync(ct);
        var polled = await PollGitHubAsync(force, ct);
        int reached = 0, promotions = 0;
        foreach (var env in await store.EnvironmentsAsync(null, ct))
        {
            var (r, p) = await ProcessEnvironmentAsync(env, ct);
            reached += r;
            promotions += p;
        }

        var deploys = await AutoDeployFirstAsync(ct);
        while (await WorkAsync(ct))
            deploys++;
        var probes = await ProbeAsync(force, ct);
        return new(synced, shipped, polled, reached, promotions, deploys, probes);
    }

    // ---- environments ---------------------------------------------------------------------------------------------------------------

    public async Task<int> SyncEnvironmentsAsync(bool force, CancellationToken ct)
    {
        var interval = TimeSpan.FromMinutes(Math.Max(1, Options.EnvironmentSyncMinutes));
        var changed = 0;
        foreach (var (host, repo) in await store.TrackedReposAsync(Lookback, ct))
        {
            var key = $"{host}|{repo}";
            if (!force && LastSync.TryGetValue(key, out var at) && Now - at < interval)
                continue;
            LastSync[key] = Now;
            try
            {
                changed += await SyncRepoAsync(host, repo, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogInformation(ex, "Environment sync for {Repo} failed", repo);
            }
        }

        return changed;
    }

    private async Task<int> SyncRepoAsync(ReviewHost host, string repo, CancellationToken ct)
    {
        var set = await catalog.LoadAsync(new FlowCatalog.Scope(host, repo, null, null), ct);
        var problems = new List<string>();
        var specs = new List<(EnvironmentSpec Spec, string Flow)>();
        foreach (var flow in new[] { set.Default }.Concat(set.Flows.Where(f => !ReferenceEquals(f, set.Default))))
            foreach (var spec in EnvironmentSpecs.Of(flow, problems))
                if (!specs.Any(s => s.Spec.Key == spec.Key))
                    specs.Add((spec, flow.Name));
        if (problems.Count > 0)
            logger.LogInformation("Environment stages of {Repo} have problems: {Problems}", repo, string.Join(" | ", problems));

        var existing = (await store.EnvironmentsAsync(repo, ct)).Where(e => e.Host == host).ToList();
        var changed = 0;
        var order = 0;
        foreach (var (spec, flowName) in specs)
        {
            var env = existing.FirstOrDefault(e => e.Key == spec.Key);
            var isNew = env is null;
            env ??= new DeployEnvironment { Id = Guid.NewGuid(), Host = host, Repo = repo, Key = spec.Key, CreatedAt = Now };
            var before = Snapshot(env);
            Apply(env, spec, flowName, order++);
            if (!isNew && Snapshot(env) == before)
                continue;
            env.UpdatedAt = Now;
            if (await store.SaveEnvironmentAsync(env, isNew, ct))
                changed++;
        }

        foreach (var stale in existing.Where(e => e.Declared && specs.All(s => s.Spec.Key != e.Key)))
        {
            stale.Declared = false;
            stale.UpdatedAt = Now;
            await store.SaveEnvironmentAsync(stale, false, ct);
            changed++;
        }

        return changed;
    }

    internal static void Apply(DeployEnvironment env, EnvironmentSpec spec, string flowName, int order)
    {
        env.Label = Cap(spec.Label, 200)!;
        env.Kind = spec.Kind;
        env.Deployer = spec.Deployer;
        env.Source = spec.Source;
        env.GitHubEnvironment = Cap(spec.GitHubEnvironment, 200);
        env.Url = Cap(spec.Url, 1000);
        env.Command = Cap(spec.Command, 2000);
        env.RollbackCommand = Cap(spec.RollbackCommand, 2000);
        env.Profile = Cap(spec.Profile, 100);
        env.ChecksJson = JsonSerializer.Serialize(spec.Checks, AfterMergeFacts.Json);
        env.SoakMinutes = spec.Soak is { } soak ? (int)soak.TotalMinutes : 0;
        env.HealthJson = spec.Health is { } h
            ? JsonSerializer.Serialize(new StoredHealth(h.Url, h.Status, h.Contains, (int)h.Window.TotalMinutes), AfterMergeFacts.Json)
            : null;
        env.PromoteJson = spec.Promote is { } p
            ? JsonSerializer.Serialize(new StoredPromote(p.Approvers.Users.ToList(), p.Approvers.Teams.ToList(), p.Checks.ToList(),
                p.Soak is { } s ? (int)s.TotalMinutes : 0), AfterMergeFacts.Json)
            : null;
        env.Rollback = spec.ProposeRollback ? "propose" : null;
        env.Production = spec.Production;
        env.Order = order;
        env.FlowName = flowName;
        env.Declared = true;
    }

    private static string Snapshot(DeployEnvironment e) => JsonSerializer.Serialize(new object?[]
    {
        e.Label, e.Kind, e.Deployer, e.Source, e.GitHubEnvironment, e.Url, e.Command, e.RollbackCommand, e.Profile, e.ChecksJson, e.SoakMinutes,
        e.HealthJson, e.PromoteJson, e.Rollback, e.Production, e.Order, e.FlowName, e.Declared,
    });

    private async Task<DeployEnvironment> UndeclaredAsync(ReviewHost host, string repo, string name, string kind, CancellationToken ct)
    {
        var key = name.Trim();
        if (key.Length is 0 or > 100)
            throw new ValidationException("environment", "environment must be 1 to 100 characters.");
        var env = new DeployEnvironment
        {
            Id = Guid.NewGuid(), Host = host, Repo = repo, Key = key, Label = key, Kind = kind,
            Deployer = kind == DeployEnvironment.KindDeploy ? DeployEnvironment.DeployerCi : null,
            Source = kind == DeployEnvironment.KindDeploy ? DeployEnvironment.SourceApi : null,
            Profile = kind == DeployEnvironment.KindLane ? key : null,
            Order = 1000, Declared = false, CreatedAt = Now, UpdatedAt = Now,
        };
        if (!await store.SaveEnvironmentAsync(env, true, ct))
            return await store.EnvironmentByNameAsync(host, repo, key, ct) ?? throw new ConflictException("The environment was created twice at once; retry.");
        logger.LogInformation("Environment {Repo}/{Key} ({Kind}) recorded without a flow declaring it", repo, key, kind);
        return env;
    }

    // ---- merged changes -------------------------------------------------------------------------------------------------------------

    public async Task<int> ShipAsync(CancellationToken ct)
    {
        var count = 0;
        foreach (var candidate in await store.MergedWithoutShippedAsync(Lookback, 20, ct))
        {
            try
            {
                var binding = router.Resolve(candidate.Host, candidate.Repo, candidate.PrNumber, null, null);
                var pr = await binding.Host.GetPullRequestAsync(binding.Target, ct);
                if (pr.State != CodeHostPullRequestState.Merged)
                    continue;
                var shipped = new ShippedChange
                {
                    Id = Guid.NewGuid(), Host = candidate.Host, Repo = candidate.Repo, PrNumber = candidate.PrNumber,
                    Title = Cap(pr.Title is { Length: > 0 } ? pr.Title : candidate.Title, 500)!,
                    Author = Cap(candidate.Owner ?? (pr.AuthorLogin is { Length: > 0 } a ? a : null), 200),
                    MergeSha = (pr.MergeCommitSha ?? pr.HeadSha).ToLowerInvariant(), MergedAt = pr.ClosedAt, ChangeFlowId = candidate.FlowId, CreatedAt = Now,
                };
                if (await store.SaveShippedAsync(shipped, ct))
                    count++;
            }
            catch (CodeHostException ex)
            {
                logger.LogInformation("Reading merged {Repo}#{Pr} failed: {Message}", candidate.Repo, candidate.PrNumber, ex.Message);
            }
        }

        return count;
    }

    // ---- CI deployments -------------------------------------------------------------------------------------------------------------

    public async Task<int> PollGitHubAsync(bool force, CancellationToken ct)
    {
        var interval = TimeSpan.FromSeconds(Math.Max(30, Options.GitHubPollSeconds));
        var count = 0;
        foreach (var env in (await store.EnvironmentsAsync(null, ct)).Where(e => e is
                     { Declared: true, Kind: DeployEnvironment.KindDeploy, Deployer: DeployEnvironment.DeployerCi, Source: DeployEnvironment.SourceGitHub }))
        {
            if (!force && LastPoll.TryGetValue(env.Id, out var at) && Now - at < interval)
                continue;
            LastPoll[env.Id] = Now;
            try
            {
                var binding = router.Resolve(env.Host, env.Repo, null, null, null);
                var listed = await binding.Host.ListDeploymentsAsync(binding.Target, env.GitHubEnvironment ?? env.Key, 10, ct);
                foreach (var deployment in (listed ?? []).OrderBy(d => d.CreatedAt))
                {
                    await RecordGitHubAsync(env, deployment, Deployment.FromGitHub, ct);
                    count++;
                }
            }
            catch (CodeHostException ex)
            {
                logger.LogInformation("Listing GitHub deployments of {Repo} {Environment} failed: {Message}", env.Repo, env.Key, ex.Message);
            }
        }

        return count;
    }

    /// <summary>GitHub #239: a <c>deployment_status</c> (or <c>deployment</c>) webhook body. Null when it names no tracked repo.</summary>
    public async Task<DeploymentDto?> RecordWebhookAsync(string eventType, JsonElement payload, CancellationToken ct)
    {
        if (!Options.Enabled)
            throw new ConflictException("After-merge tracking is off (TeamHome:AfterMerge:Enabled).", "after_merge_off");
        if (eventType is not ("deployment_status" or "deployment"))
            return null;
        var repo = payload.TryGetProperty("repository", out var r) && r.TryGetProperty("full_name", out var name) ? name.GetString() : null;
        if (repo is not { Length: > 0 } || !payload.TryGetProperty("deployment", out var d) || CodeHostDeployments.Parse(d) is not { } deployment)
            throw new ValidationException("payload", "The webhook body has no repository.full_name or deployment.");
        if (eventType == "deployment_status" && payload.TryGetProperty("deployment_status", out var status))
            deployment = CodeHostDeployments.WithStatus(deployment, status);
        var env = await store.EnvironmentByNameAsync(ReviewHost.GitHub, repo, deployment.Environment, ct)
            ?? await UndeclaredAsync(ReviewHost.GitHub, repo, deployment.Environment, DeployEnvironment.KindDeploy, ct);
        var row = await RecordGitHubAsync(env, deployment, Deployment.FromWebhook, ct);
        return ToDto(row, env);
    }

    private Task<Deployment> RecordGitHubAsync(DeployEnvironment env, CodeHostDeployment d, string source, CancellationToken ct)
    {
        var status = GitHubStatus(d.State);
        var final = status is Deployment.Succeeded or Deployment.Failed or Deployment.Inactive;
        var release = d.Ref is { Length: > 0 } r && r != d.Sha && VersionLike().IsMatch(r) ? r : null;
        return RecordAsync(env, new ReportDeploymentRequest(env.Repo, env.Key, d.Sha, status, release, "github:" + d.Id, d.Creator, d.EnvironmentUrl,
            d.LogUrl, d.Description, env.Host, d.CreatedAt, final ? d.StateAt : null), source, ct);
    }

    internal static string GitHubStatus(string? state) => state switch
    {
        "success" => Deployment.Succeeded,
        "failure" or "error" => Deployment.Failed,
        "inactive" => Deployment.Inactive,
        "in_progress" => Deployment.Running,
        _ => Deployment.Queued,
    };

    /// <summary>GitHub #239: <c>POST /api/deployments</c>.</summary>
    public async Task<DeploymentDto> ReportDeploymentAsync(ReportDeploymentRequest request, string reporter, CancellationToken ct)
    {
        if (!Options.Enabled)
            throw new ConflictException("After-merge tracking is off (TeamHome:AfterMerge:Enabled).", "after_merge_off");
        var repo = Required(request.Repo, "repo", 300);
        var envName = Required(request.Environment, "environment", 100);
        Sha(request.Sha);
        DeploymentStatus(request.Status);
        var host = request.Host ?? ReviewHost.GitHub;
        var env = await store.EnvironmentByNameAsync(host, repo, envName, ct) ?? await UndeclaredAsync(host, repo, envName, DeployEnvironment.KindDeploy, ct);
        if (env.Kind == DeployEnvironment.KindLane)
            throw new ValidationException("environment", $"'{env.Key}' is a test lane: post a test run to /api/test-runs instead.");
        var row = await RecordAsync(env, request with { Repo = env.Repo, StartedBy = request.StartedBy ?? reporter }, Deployment.FromApi, ct);
        return ToDto(row, env);
    }

    private async Task<Deployment> RecordAsync(DeployEnvironment env, ReportDeploymentRequest request, string source, CancellationToken ct)
    {
        var status = DeploymentStatus(request.Status);
        var externalId = Cap(request.ExternalId?.Trim(), 200);
        var row = externalId is { Length: > 0 } ? await store.DeploymentByExternalAsync(env.Id, externalId, ct) : null;
        var isNew = row is null;
        row ??= new Deployment
        {
            Id = Guid.NewGuid(), EnvironmentId = env.Id, Host = env.Host, Repo = env.Repo, Deployer = env.Deployer ?? DeployEnvironment.DeployerCi,
            Source = source, ExternalId = externalId, CreatedAt = request.StartedAt ?? Now,
        };
        var previous = isNew ? null : row.Status;
        row.Sha = Sha(request.Sha);
        // A CI environment's confirmed rollback is done by CI: its next deployment of the previous good SHA is that rollback.
        var adopted = isNew ? await RequestedRollbackAsync(env, row.Sha, ct) : null;
        if (adopted is { } rollbackFor)
        {
            row.IsRollback = true;
            row.RollbackOfId = rollbackFor.Watch.DeploymentId;
        }

        row.Release = Cap(request.Release?.Trim(), 200) ?? row.Release;
        row.Status = status;
        row.StartedBy ??= Cap(request.StartedBy, 200);
        row.Url = Cap(request.Url, 1000) ?? row.Url;
        row.LogUrl = Cap(request.LogUrl, 1000) ?? row.LogUrl;
        row.Note = Cap(request.Note, 2000) ?? row.Note;
        if (status == Deployment.Running)
            row.StartedAt ??= request.StartedAt ?? Now;
        if (status is Deployment.Succeeded or Deployment.Failed or Deployment.Inactive)
            row.FinishedAt ??= request.FinishedAt ?? Now;
        if (!await store.SaveDeploymentAsync(row, isNew, ct))
            return externalId is { Length: > 0 } ? await store.DeploymentByExternalAsync(env.Id, externalId, ct) ?? row : row;
        if (adopted is { } done)
        {
            done.Requested.Status = Deployment.Inactive;
            done.Requested.Note = Cap($"done by the CI deployment {externalId ?? row.Id.ToString("D")}", 2000);
            done.Requested.FinishedAt = Now;
            await store.SaveDeploymentAsync(done.Requested, false, ct);
            done.Watch.RollbackDeploymentId = row.Id;
            done.Watch.UpdatedAt = Now;
            await store.SaveWatchAsync(done.Watch, false, ct);
        }

        if (previous != status)
        {
            logger.LogInformation("Deployment of {Repo} {Sha} to {Environment}: {Status} ({Source})", env.Repo, row.Sha, env.Key, status, source);
            await AfterDeploymentAsync(env, row, ct);
        }

        return row;
    }

    private async Task AfterDeploymentAsync(DeployEnvironment env, Deployment d, CancellationToken ct)
    {
        var promotion = d.PromotionId is Guid pid ? await store.PromotionAsync(pid, ct) : await store.PromotionForAsync(env.Id, d.Sha, ct);
        if (promotion is { State: Promotion.Approved or Promotion.Deploying } && d.Status is Deployment.Succeeded or Deployment.Failed)
        {
            promotion.State = d.Status == Deployment.Succeeded ? Promotion.Done : Promotion.Failed;
            promotion.DeploymentId = d.Id;
            await store.SavePromotionAsync(promotion, false, ct);
        }

        if (d.IsRollback && d.Status is Deployment.Succeeded or Deployment.Failed
            && (await store.WatchesAsync([], [HealthWatch.RollbackRunning], ct)).FirstOrDefault(w => w.RollbackDeploymentId == d.Id) is { } rolled)
        {
            rolled.RollbackState = d.Status == Deployment.Failed ? HealthWatch.RollbackFailed : HealthWatch.RollbackDone;
            rolled.UpdatedAt = Now;
            await store.SaveWatchAsync(rolled, false, ct);
        }

        if (d.Status == Deployment.Succeeded)
            await StartWatchAsync(env, d, ct);
        await ProcessEnvironmentAsync(env, ct);
    }

    // ---- test runs ------------------------------------------------------------------------------------------------------------------

    /// <summary>GitHub #239: <c>POST /api/test-runs</c>.</summary>
    public async Task<TestRunDto> ReportTestRunAsync(ReportTestRunRequest request, string reporter, CancellationToken ct)
    {
        if (!Options.Enabled)
            throw new ConflictException("After-merge tracking is off (TeamHome:AfterMerge:Enabled).", "after_merge_off");
        var repo = Required(request.Repo, "repo", 300);
        var name = Required(request.Name, "name", 100);
        var sha = Sha(request.Sha);
        var status = TestStatus(request.Status);
        var host = request.Host ?? ReviewHost.GitHub;
        DeployEnvironment? env = null;
        if (request.Environment is { Length: > 0 } envName)
            env = await store.EnvironmentByNameAsync(host, repo, envName, ct) ?? await UndeclaredAsync(host, repo, envName, DeployEnvironment.KindLane, ct);
        else
            env = (await store.EnvironmentsAsync(repo, ct)).FirstOrDefault(e => e.Host == host && e.Kind == DeployEnvironment.KindLane
                && (string.Equals(e.Profile, name, StringComparison.OrdinalIgnoreCase) || string.Equals(e.Key, name, StringComparison.OrdinalIgnoreCase)));

        var source = Cap(request.Source?.Trim(), 40) is { Length: > 0 } s ? s : "api";
        var externalId = Cap(request.ExternalId?.Trim(), 200);
        var run = externalId is { Length: > 0 } ? await store.TestRunByExternalAsync(repo, source, externalId, ct) : null;
        var isNew = run is null;
        run ??= new TestRun { Id = Guid.NewGuid(), Host = host, Repo = env?.Repo ?? repo, Source = source, ExternalId = externalId, CreatedAt = Now };
        var previous = isNew ? null : run.Status;
        run.EnvironmentId = env?.Id ?? run.EnvironmentId;
        run.Name = name;
        run.Sha = sha;
        run.Release = Cap(request.Release?.Trim(), 200) ?? run.Release;
        run.Status = status;
        run.PassedCount = request.Passed ?? run.PassedCount;
        run.FailedCount = request.Failed ?? run.FailedCount;
        run.SkippedCount = request.Skipped ?? run.SkippedCount;
        run.Url = Cap(request.Url, 1000) ?? run.Url;
        run.Summary = Cap(request.Summary, 4000) ?? run.Summary;
        run.StartedAt ??= request.StartedAt ?? Now;
        if (status != TestRun.Running)
            run.FinishedAt ??= request.FinishedAt ?? Now;
        if (!await store.SaveTestRunAsync(run, isNew, ct))
            run = externalId is { Length: > 0 } ? await store.TestRunByExternalAsync(repo, source, externalId, ct) ?? run : run;
        else if (previous != status && env is not null)
        {
            logger.LogInformation("Test run {Name} of {Repo} at {Sha} in {Environment}: {Status} (by {Reporter})", name, repo, sha, env.Key, status, reporter);
            if (env.Kind == DeployEnvironment.KindDeploy && status == TestRun.Failed)
                await FailChecksAsync(env, run, ct);
            await ProcessEnvironmentAsync(env, ct);
            // A check that passed may complete a promotion's required checks: the gate's state is read live, so nothing to store.
        }

        return ToDto(run);
    }

    /// <summary>A check failed in a deploy environment: the changes that arrived with that SHA are marked failed (D13).</summary>
    private async Task FailChecksAsync(DeployEnvironment env, TestRun run, CancellationToken ct)
    {
        var touched = new List<int>();
        foreach (var reach in (await store.ReachesForEnvironmentAsync(env.Id, ct)).Where(r => r.Sha == run.Sha && r.State == ChangeReach.Deployed))
        {
            reach.State = ChangeReach.Failed;
            reach.TestRunId = run.Id;
            reach.Detail = $"check {run.Name} failed at {AfterMergeFacts.Short(run.Sha)}";
            reach.SeenAt = null;
            reach.UpdatedAt = Now;
            await store.SaveReachAsync(reach, false, ct);
            touched.Add(reach.PrNumber);
        }

        await RestripAsync(env.Repo, touched, ct);
    }

    // ---- reaches and promotions -----------------------------------------------------------------------------------------------------

    private sealed record Position(Guid Id, bool IsTest, string Sha, string? Release, string Status, DateTime At, bool IsRollback);

    private async Task<Position?> PositionAsync(DeployEnvironment env, CancellationToken ct)
    {
        if (env.Kind == DeployEnvironment.KindLane)
            return (await store.TestRunsAsync(env.Id, 1, ct)).FirstOrDefault() is { } t
                ? new Position(t.Id, true, t.Sha, t.Release, t.Status, t.FinishedAt ?? t.CreatedAt, false)
                : null;
        return (await store.DeploymentsAsync(env.Id, 10, ct)).FirstOrDefault(d => d.Status is not (Deployment.Queued or Deployment.Requested or Deployment.Inactive))
            is { } d
            ? new Position(d.Id, false, d.Sha, d.Release, d.Status, d.FinishedAt ?? d.StartedAt ?? d.CreatedAt, d.IsRollback)
            : null;
    }

    private static string ReachState(Position p) => p.Status switch
    {
        Deployment.Succeeded => ChangeReach.Deployed,
        TestRun.Passed => ChangeReach.Passed,
        Deployment.Failed => ChangeReach.Failed,
        _ => ChangeReach.Deploying,
    };

    /// <summary>Works out which shipped changes the environment's newest deployment or run contains, then opens the next promotion.</summary>
    public async Task<(int Reached, int Promotions)> ProcessEnvironmentAsync(DeployEnvironment env, CancellationToken ct)
    {
        var position = await PositionAsync(env, ct);
        if (position is null)
            return (0, 0);
        var reaches = await store.ReachesForEnvironmentAsync(env.Id, ct);
        var touched = new List<int>();
        foreach (var change in await store.ShippedSinceAsync(env.Host, env.Repo, Lookback, ct))
        {
            var reach = reaches.FirstOrDefault(r => r.ShippedChangeId == change.Id);
            var state = ReachState(position);
            // Already at this deployment or run: it only moves on from deploying (a check or health failure recorded on it stays).
            if (reach is not null && (reach.DeploymentId == position.Id || reach.TestRunId == position.Id)
                && (reach.State != ChangeReach.Deploying || state == ChangeReach.Deploying))
                continue;
            var settled = reach is { State: ChangeReach.Deployed or ChangeReach.Passed };
            if (settled && !position.IsRollback)
                continue;
            var contains = await ContainsAsync(env, change.MergeSha, position.Sha, ct);
            if (!contains)
            {
                if (settled && position.IsRollback && position.Status == Deployment.Succeeded)
                {
                    reach!.State = ChangeReach.RolledBack;
                    reach.Detail = $"rolled back to {AfterMergeFacts.Short(position.Sha)}";
                    reach.UpdatedAt = Now;
                    await store.SaveReachAsync(reach, false, ct);
                    touched.Add(change.PrNumber);
                }

                continue;
            }

            if (settled)
                continue;
            var isNew = reach is null;
            reach ??= new ChangeReach
            {
                Id = Guid.NewGuid(), ShippedChangeId = change.Id, EnvironmentId = env.Id, Host = env.Host, Repo = env.Repo, PrNumber = change.PrNumber,
                CreatedAt = Now,
            };
            if (reach.State != state)
                reach.SeenAt = null;
            reach.Sha = position.Sha;
            reach.DeploymentId = position.IsTest ? null : position.Id;
            reach.TestRunId = position.IsTest ? position.Id : null;
            reach.State = state;
            reach.Detail = null;
            reach.At = position.At;
            reach.UpdatedAt = Now;
            if (await store.SaveReachAsync(reach, isNew, ct))
                touched.Add(change.PrNumber);
        }

        await RestripAsync(env.Repo, touched, ct);
        var opened = await OpenPromotionAsync(env, position, ct);
        return (touched.Count, opened);
    }

    private async Task<bool> ContainsAsync(DeployEnvironment env, string mergeSha, string sha, CancellationToken ct)
    {
        if (string.Equals(mergeSha, sha, StringComparison.OrdinalIgnoreCase))
            return true;
        var key = $"{env.Host}|{env.Repo}|{mergeSha}|{sha}";
        if (ContainsCache.TryGetValue(key, out var known))
            return known;
        try
        {
            var binding = router.Resolve(env.Host, env.Repo, null, null, null);
            var comparison = await binding.Host.CompareAsync(binding.Target, mergeSha, sha, ct);
            var contains = comparison.BehindBy == 0;
            if (ContainsCache.Count > 50_000)
                ContainsCache.Clear();
            ContainsCache[key] = contains;
            return contains;
        }
        catch (CodeHostException ex)
        {
            logger.LogInformation("Comparing {Merge}...{Sha} in {Repo} failed: {Message}", mergeSha, sha, env.Repo, ex.Message);
            return false;
        }
    }

    private async Task<DeployEnvironment?> NextAsync(DeployEnvironment env, CancellationToken ct) =>
        (await store.EnvironmentsAsync(env.Repo, ct)).Where(e => e.Host == env.Host && e.Declared && e.Order > env.Order).MinBy(e => e.Order);

    /// <summary>A release that passed here opens the promotion into the next environment (or deploys an ungated Antiphon one).</summary>
    private async Task<int> OpenPromotionAsync(DeployEnvironment env, Position position, CancellationToken ct)
    {
        if (!env.Declared || position.Status is not (Deployment.Succeeded or TestRun.Passed) || position.IsRollback)
            return 0;
        if (await NextAsync(env, ct) is not { } next)
            return 0;
        var promote = AfterMergeFacts.PromoteOf(next);
        if (promote is null)
        {
            if (next.Deployer == DeployEnvironment.DeployerAntiphon)
                await QueueDeployAsync(next, position.Sha, position.Release, null, $"{env.Label} passed", false, null, ct);
            return 0;
        }

        if (await store.PromotionForAsync(next.Id, position.Sha, ct) is not null)
            return 0;
        foreach (var older in (await store.PromotionsAsync(next.Repo, [Promotion.Waiting], ct)).Where(p => p.EnvironmentId == next.Id))
        {
            older.State = Promotion.Superseded;
            older.Note = $"{AfterMergeFacts.Short(position.Sha)} reached {env.Label} after it";
            await store.SavePromotionAsync(older, false, ct);
        }

        var soak = Math.Max(promote.SoakMinutes, env.SoakMinutes);
        var promotion = new Promotion
        {
            Id = Guid.NewGuid(), EnvironmentId = next.Id, FromEnvironmentId = env.Id, Host = env.Host, Repo = env.Repo, Sha = position.Sha,
            Release = position.Release, State = Promotion.Waiting, ChecksJson = JsonSerializer.Serialize(promote.Checks, AfterMergeFacts.Json),
            SoakUntil = soak > 0 ? position.At.AddMinutes(soak) : null, CreatedAt = Now,
        };
        if (!await store.SavePromotionAsync(promotion, true, ct))
            return 0;
        logger.LogInformation("Promotion of {Repo} {Sha} from {From} to {To} waits for {Approvers}", env.Repo, position.Sha, env.Key, next.Key,
            string.Join(", ", promote.Approvers));
        await RestripEnvironmentAsync(env, ct);
        return 1;
    }

    /// <summary>The first environment after merge, when Antiphon deploys it with no gate, gets the newest merged change.</summary>
    private async Task<int> AutoDeployFirstAsync(CancellationToken ct)
    {
        var queued = 0;
        foreach (var repo in (await store.EnvironmentsAsync(null, ct)).Where(e => e.Declared).GroupBy(e => (e.Host, e.Repo)))
        {
            var first = repo.MinBy(e => e.Order)!;
            if (first.Deployer != DeployEnvironment.DeployerAntiphon || first.PromoteJson is not null)
                continue;
            var newest = (await store.ShippedSinceAsync(first.Host, first.Repo, Lookback, ct)).MaxBy(s => s.MergedAt ?? s.CreatedAt);
            if (newest is not null && await QueueDeployAsync(first, newest.MergeSha, null, null, $"#{newest.PrNumber} merged", false, null, ct) is not null)
                queued++;
        }

        return queued;
    }

    private async Task<Deployment?> QueueDeployAsync(DeployEnvironment env, string sha, string? release, Guid? promotionId, string why, bool rollback,
        Guid? rollbackOf, CancellationToken ct)
    {
        // Promoted or rolled back on purpose: always run. Otherwise (auto-deploy) a SHA is deployed once.
        if (!rollback && promotionId is null && (await store.DeploymentsAsync(env.Id, 20, ct)).Any(d => d.Sha == sha && !d.IsRollback))
            return null;
        var deployment = new Deployment
        {
            Id = Guid.NewGuid(), EnvironmentId = env.Id, Host = env.Host, Repo = env.Repo, Sha = sha, Release = release, Status = Deployment.Queued,
            Deployer = DeployEnvironment.DeployerAntiphon, Source = Deployment.FromAntiphon, StartedBy = "antiphon", Note = Cap(why, 2000),
            PromotionId = promotionId, IsRollback = rollback, RollbackOfId = rollbackOf, CreatedAt = Now,
        };
        await store.SaveDeploymentAsync(deployment, true, ct);
        signal.Nudge();
        logger.LogInformation("Queued {Kind} of {Repo} {Sha} to {Environment}: {Why}", rollback ? "rollback" : "deploy", env.Repo, sha, env.Key, why);
        return deployment;
    }

    /// <summary>Runs one queued Antiphon deploy (or rollback). False when nothing was queued.</summary>
    public async Task<bool> WorkAsync(CancellationToken ct)
    {
        if (await store.ClaimQueuedDeployAsync(Now, ct) is not { } deployment)
            return false;
        var env = await store.EnvironmentAsync(deployment.EnvironmentId, ct);
        var command = deployment.IsRollback ? env?.RollbackCommand ?? env?.Command : env?.Command;
        string? error;
        string? log = null;
        if (env is null || command is not { Length: > 0 })
            error = "The environment has no command to run.";
        else if (await changeStore.LocalRepositoryPathAsync(env.Repo, ct) is not { } checkout)
            error = $"No project has a local checkout of {env.Repo}: add it as a project so Antiphon can run its deploy command.";
        else
        {
            var result = await runner.RunAsync(new DeployJob(deployment.Id, env.Repo, env.Key, command, checkout, deployment.Sha, deployment.Release,
                deployment.IsRollback, TimeSpan.FromMinutes(Math.Max(1, Options.DeployTimeoutMinutes))), ct);
            error = result.Error;
            log = result.LogTail;
        }

        deployment.Status = error is null ? Deployment.Succeeded : Deployment.Failed;
        deployment.Note = Cap(error ?? deployment.Note, 2000);
        deployment.Log = log is { Length: > 8000 } ? log[^8000..] : log;
        deployment.FinishedAt = Now;
        await store.SaveDeploymentAsync(deployment, false, ct);
        logger.LogInformation("Antiphon {Kind} of {Repo} {Sha} to {Environment}: {Status}{Error}", deployment.IsRollback ? "rollback" : "deploy",
            deployment.Repo, deployment.Sha, env?.Key, deployment.Status, error is null ? "" : $" ({error})");
        if (env is not null)
            await AfterDeploymentAsync(env, deployment, ct);
        return true;
    }

    // ---- strips ---------------------------------------------------------------------------------------------------------------------

    private async Task RestripAsync(string repo, IEnumerable<int> prNumbers, CancellationToken ct)
    {
        foreach (var pr in prNumbers.Distinct())
        {
            if (await flowStore.ForPrAsync(repo, pr, ct) is not { } row)
                continue;
            try
            {
                await flows.StripAsync(row, save: true, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogInformation(ex, "Restriping {Repo}#{Pr} failed", repo, pr);
            }
        }
    }

    private async Task RestripEnvironmentAsync(DeployEnvironment env, CancellationToken ct) =>
        await RestripAsync(env.Repo, (await store.ReachesForEnvironmentAsync(env.Id, ct)).Select(r => r.PrNumber), ct);

    // ---- validation -----------------------------------------------------------------------------------------------------------------

    internal static string DeploymentStatus(string? status) => status?.Trim().ToLowerInvariant() switch
    {
        "queued" or "pending" or "waiting" => Deployment.Queued,
        "running" or "in_progress" or "started" or "deploying" => Deployment.Running,
        "succeeded" or "success" or "done" or "ok" => Deployment.Succeeded,
        "failed" or "failure" or "error" => Deployment.Failed,
        "inactive" => Deployment.Inactive,
        _ => throw new ValidationException("status", "status must be queued, running, succeeded, failed or inactive."),
    };

    internal static string TestStatus(string? status) => status?.Trim().ToLowerInvariant() switch
    {
        "running" or "in_progress" or "started" or "queued" => TestRun.Running,
        "passed" or "success" or "succeeded" or "green" => TestRun.Passed,
        "failed" or "failure" or "error" or "red" => TestRun.Failed,
        _ => throw new ValidationException("status", "status must be running, passed or failed."),
    };

    internal static string Sha(string? sha)
    {
        var text = sha?.Trim().ToLowerInvariant() ?? "";
        if (!ShaPattern().IsMatch(text))
            throw new ValidationException("sha", "sha must be a commit SHA (7 to 64 hex characters).");
        return text;
    }

    private static string Required(string? text, string field, int max)
    {
        var value = text?.Trim() ?? "";
        if (value.Length == 0 || value.Length > max)
            throw new ValidationException(field, $"{field} is required (at most {max} characters).");
        return value;
    }

    internal static string? Cap(string? text, int max) => text is null ? null : text.Length <= max ? text : text[..max];

    [GeneratedRegex("^[0-9a-f]{7,64}$")]
    private static partial Regex ShaPattern();

    [GeneratedRegex(@"^(v|release[-/])?\d+(\.\d+)*([-+.][0-9A-Za-z.-]+)?$")]
    private static partial Regex VersionLike();
}
