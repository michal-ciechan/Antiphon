using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Flows;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.AfterMerge;

/// <summary>GitHub #239: an environment's health watch, as stored (<see cref="DeployEnvironment.HealthJson"/>).</summary>
public sealed record StoredHealth(string Url, int Status, string? Contains, int WindowMinutes);

/// <summary>GitHub #239: an environment's promotion gate, as stored (<see cref="DeployEnvironment.PromoteJson"/>).</summary>
public sealed record StoredPromote(List<string> Users, List<string> Teams, List<string> Checks, int SoakMinutes)
{
    public IEnumerable<string> Approvers => Users.Select(u => "@" + u).Concat(Teams.Select(t => "team " + t));
}

/// <summary>GitHub #239: reading what an environment stores, and where a change is in each environment (its strip's facts).</summary>
public static class AfterMergeFacts
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static StoredPromote? PromoteOf(DeployEnvironment env) =>
        string.IsNullOrWhiteSpace(env.PromoteJson) ? null : JsonSerializer.Deserialize<StoredPromote>(env.PromoteJson, Json);

    public static StoredHealth? HealthOf(DeployEnvironment env) =>
        string.IsNullOrWhiteSpace(env.HealthJson) ? null : JsonSerializer.Deserialize<StoredHealth>(env.HealthJson, Json);

    public static List<string> ListOf(string? json) =>
        string.IsNullOrWhiteSpace(json) ? [] : JsonSerializer.Deserialize<List<string>>(json, Json) ?? [];

    public static string Short(string sha) => sha.Length > 7 ? sha[..7] : sha;

    public static string Release(string sha, string? release) => release is { Length: > 0 } && release != sha ? release : Short(sha);

    /// <summary>The change's facts per environment stage: its reach, or a promotion into the environment that waits on people.</summary>
    public static async Task<IReadOnlyList<FlowEnvironmentFact>> ForChangeAsync(IAfterMergeStore store, string repo, int prNumber, DateTime now,
        CancellationToken ct)
    {
        var reaches = await store.ReachesForChangeAsync(repo, prNumber, ct);
        var environments = await store.EnvironmentsAsync(repo, ct);
        if (environments.Count == 0)
            return [];
        var promotions = await store.PromotionsAsync(repo, [Promotion.Waiting, Promotion.Approved, Promotion.Deploying], ct);
        var facts = new List<FlowEnvironmentFact>();
        ChangeReach? previous = null;
        foreach (var env in environments.OrderBy(e => e.Order))
        {
            var reach = reaches.FirstOrDefault(r => r.EnvironmentId == env.Id);
            if (reach is not null)
                facts.Add(new FlowEnvironmentFact(env.Key, StateOf(reach), reach.Detail ?? DetailOf(env, reach)));
            else if (previous is { State: ChangeReach.Deployed or ChangeReach.Passed }
                && promotions.Where(p => p.EnvironmentId == env.Id && p.CreatedAt >= previous.At).MaxBy(p => p.CreatedAt) is { } promotion)
            {
                var approvers = string.Join(", ", PromoteOf(env)?.Approvers ?? []);
                facts.Add(promotion.State switch
                {
                    Promotion.Waiting => new FlowEnvironmentFact(env.Key, FlowStageStates.Waiting,
                        $"promotion of {Release(promotion.Sha, promotion.Release)} waits for {approvers}", approvers),
                    Promotion.Approved => new FlowEnvironmentFact(env.Key, FlowStageStates.Current,
                        $"promotion approved by {promotion.DecidedBy}; waiting for the deploy"),
                    _ => new FlowEnvironmentFact(env.Key, FlowStageStates.Current, $"deploying {Release(promotion.Sha, promotion.Release)}"),
                });
            }

            previous = reach;
        }

        return facts;
    }

    public static string StateOf(ChangeReach reach) => reach.State switch
    {
        ChangeReach.Deploying => FlowStageStates.Current,
        ChangeReach.Deployed or ChangeReach.Passed => FlowStageStates.Done,
        _ => FlowStageStates.Failed,
    };

    public static string DetailOf(DeployEnvironment env, ChangeReach reach) => reach.State switch
    {
        ChangeReach.Deploying => $"deploying {Short(reach.Sha)}",
        ChangeReach.Deployed => $"deployed in {Short(reach.Sha)}",
        ChangeReach.Passed => $"{env.Profile ?? env.Key} passed at {Short(reach.Sha)}",
        ChangeReach.RolledBack => "rolled back",
        _ => $"failed at {Short(reach.Sha)}",
    };
}
