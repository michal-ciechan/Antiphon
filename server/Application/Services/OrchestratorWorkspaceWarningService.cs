using System.Security.Cryptography;
using System.Text;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-0251 S3: raise one Warning incident when a declared orchestrator launches
/// from a non-Dedicated workspace. Detection only — the launch already proceeded.
///
/// <para>CARD-1729 Phase 9: the attachment, board, project and incident reads go through
/// <see cref="IOrchestratorWorkspaceWarningStore"/> (all untracked, as before) and the incident is saved through
/// <see cref="IUnitOfWork"/>.</para>
/// </summary>
public sealed class OrchestratorWorkspaceWarningService
{
    public const string FingerprintPrefix = "fp=";

    private readonly IOrchestratorWorkspaceWarningStore _store;
    private readonly IUnitOfWork _work;
    private readonly IOrchestratorWorkspaceProbe _gatherer;
    private readonly TimeProvider _time;
    private readonly ILogger<OrchestratorWorkspaceWarningService> _logger;

    public OrchestratorWorkspaceWarningService(
        IOrchestratorWorkspaceWarningStore store,
        IUnitOfWork work,
        IOrchestratorWorkspaceProbe gatherer,
        TimeProvider time,
        ILogger<OrchestratorWorkspaceWarningService> logger)
    {
        _store = store;
        _work = work;
        _gatherer = gatherer;
        _time = time;
        _logger = logger;
    }

    public Task MaybeRaiseForStandingAgentAsync(
        Agent agent, Guid? sessionId, CancellationToken ct) =>
        MaybeRaiseAsync(agent, sessionId, declaredByTaskKind: false, ct);

    public Task MaybeRaiseForOrchestratorTaskAsync(
        Agent agent, Guid? sessionId, CancellationToken ct) =>
        MaybeRaiseAsync(agent, sessionId, declaredByTaskKind: true, ct);

    internal static string Fingerprint(string cwd, OrchestratorWorkspaceState state, OrchestratorWorkspaceCli cli)
    {
        var payload = $"{cwd}|{state}|{cli}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexString(hash)[..8].ToLowerInvariant();
    }

    private async Task MaybeRaiseAsync(
        Agent agent, Guid? sessionId, bool declaredByTaskKind, CancellationToken ct)
    {
        try
        {
            if (!declaredByTaskKind && !await HasOrchestratorBundleAsync(agent.Id, ct))
                return;

            var project = await ResolveProjectAsync(agent, ct);
            if (project?.OrchestratorWorkspaceAcknowledgedAt is not null)
                return;

            var cwd = agent.WorkingDirectory;
            if (string.IsNullOrWhiteSpace(cwd))
                return;

            var cli = OrchestratorWorkspaceLayout.CliFromKind(agent.Kind);
            var facts = await _gatherer.GatherAsync(cwd, cli, ct);
            var home = _gatherer.ReadHomeFromProfile(cwd);
            var state = OrchestratorWorkspaceLayout.Classify(facts, cli, home);
            if (state == OrchestratorWorkspaceState.Dedicated)
                return;

            var fp = Fingerprint(Path.GetFullPath(cwd), state, cli);
            var key = FingerprintPrefix + fp;
            if (await _store.HasWarningAsync(agent.Id, key, ct))
                return;

            var sibling = OrchestratorWorkspaceLayout.ProposedSiblingPath(cwd);
            var message =
                $"Orchestrator '{agent.Name}' is launching from {state} at {cwd.Replace('\\', '/')} "
                + $"(not a dedicated sibling workspace). Preview with scripts/antiphon orchestrator-workspace plan. "
                + $"Proposed sibling: {sibling}. {key}";

            _store.AddIncident(new AgentIncident
            {
                Id = Guid.NewGuid(),
                AgentId = agent.Id,
                SessionId = sessionId,
                Kind = AgentIncidentKind.OrchestratorWorkspaceUnconfigured,
                Severity = AlertSeverity.Warning,
                Message = Truncate(message, AgentIncident.MessageMaxLength),
                FailureReason = key,
                CreatedAt = _time.GetUtcNow().UtcDateTime,
            });
            await _work.SaveAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                ex,
                "Orchestrator workspace warning failed for agent {AgentId}; launch is unaffected",
                agent.Id);
        }
    }

    private async Task<bool> HasOrchestratorBundleAsync(Guid agentId, CancellationToken ct)
    {
        // AgentBundleAttachments.LoadAsync for one agent: the same read, unknown keys dropped and logged.
        var rows = await _store.ReadBundleAttachmentsAsync(agentId, ct);
        var keys = AgentBundleAttachments.ResolveKeys(rows, _logger).GetValueOrDefault(agentId, []);
        return keys.Contains(InstructionBundles.Orchestrator, StringComparer.Ordinal);
    }

    private async Task<Project?> ResolveProjectAsync(Agent agent, CancellationToken ct)
    {
        if (agent.BoardId is Guid boardId)
        {
            var board = await _store.ReadBoardProjectAsync(boardId, ct);
            if (board.Found)
                return await _store.FindProjectAsync(board.ProjectId, ct);
        }

        var workingDirectory = agent.WorkingDirectory;
        if (string.IsNullOrWhiteSpace(workingDirectory))
            return null;

        var candidates = await _store.ListRepositoryPathCandidatesAsync(
            WorkingDirectoryIdentity.CandidatePattern(workingDirectory), ct);
        return candidates.FirstOrDefault(p => WorkingDirectoryIdentity.Same(p.LocalRepositoryPath, workingDirectory));
    }

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max];
}
