using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Composes the session-scoped launch identity and instructions for an agent launch.
/// Both cardless and card-backed sessions use this so a card session has the same
/// bundle contract and delegation credential as a standing interactive session.
/// </summary>
public sealed class AgentSessionLaunchComposer
{
    private readonly AppDbContext _db;
    private readonly DelegationSettings _delegationSettings;
    private readonly AgentRegistry _agentRegistry;
    private readonly AgentTuiLaunchResolver? _launchResolver;
    private readonly ILogger<AgentSessionLaunchComposer> _logger;
    private readonly PolicyRefreshSettings _policyRefresh;
    private readonly IAgentKindIntegrations _kindIntegrations;

    public AgentSessionLaunchComposer(
        AppDbContext db,
        IOptions<DelegationSettings> delegationSettings,
        AgentRegistry agentRegistry,
        ILogger<AgentSessionLaunchComposer> logger,
        AgentTuiLaunchResolver? launchResolver = null,
        IOptions<SupervisionSettings>? supervisionSettings = null,
        // Codex boundary: optional for hand-built harnesses, which get the launch-only default.
        IAgentKindIntegrations? kindIntegrations = null)
    {
        _db = db;
        _kindIntegrations = kindIntegrations ?? AgentKindIntegrations.Default;
        _delegationSettings = delegationSettings.Value;
        _agentRegistry = agentRegistry;
        _logger = logger;
        _launchResolver = launchResolver;
        _policyRefresh = supervisionSettings?.Value.PolicyRefresh ?? new PolicyRefreshSettings();
    }

    public async Task<AgentLaunchComposition> ComposeForAgentAsync(Agent agent, CancellationToken ct)
    {
        var (delegationToken, delegationTokenHash) = AgentTaskService.NewToken();
        var extraEnv = new Dictionary<string, string>
        {
            ["ANTIPHON_API"] = _delegationSettings.ApiBaseUrl,
            ["ANTIPHON_AGENT_ID"] = agent.Id.ToString("D"),
            ["ANTIPHON_TASK_TOKEN"] = delegationToken,
        };

        var attachedKeys = await AgentBundleAttachments.LoadAsync(new AgentBundleAttachmentStore(_db), agent.Id, _logger, ct);
        string? instructionsVersion = null;
        if (attachedKeys.Contains(InstructionBundles.Orchestrator, StringComparer.Ordinal))
        {
            extraEnv["ANTIPHON_ORCHESTRATOR"] = "1";
            OrchestratorInstructionsLaunch.Apply(extraEnv, _delegationSettings);
            if (_delegationSettings.OrchestratorInstructions.Enabled)
            {
                instructionsVersion = await _db.OrchestratorInstructionsStates.AsNoTracking()
                    .Where(state => state.Id == OrchestratorInstructionsState.FleetId)
                    .Select(state => state.Version)
                    .FirstOrDefaultAsync(ct);
            }
        }

        var profileKind = await PeekProfileKindAsync(agent, ct);
        var isClaudeCode = profileKind == AgentKind.ClaudeCode;
        var isGrok = profileKind == AgentKind.Grok;
        // Codex boundary: the kind's own launch flags and instruction channel (docs/agent-kinds.md).
        var integration = profileKind is { } kind ? _kindIntegrations.For(kind) : null;
        var contribution = integration?.ComposeLaunch(new AgentKindLaunchContext(agent.ModelLevel))
            ?? AgentKindLaunchContribution.None;
        var extraArgs = new List<string>();
        string? composedStamp = null;
        GrokRulesPayload? rulesPayload = null;
        if (isClaudeCode || isGrok || contribution.TakesComposedInstructions)
        {
            var sessionName = agent.Name.Trim();
            if (isClaudeCode && sessionName.Length > 0)
                extraArgs.AddRange(["--name", sessionName]);

            extraArgs.AddRange(contribution.Args);

            if (isGrok)
            {
                extraArgs.AddRange([
                    GrokLaunchArgs.ReasoningEffortFlag,
                    GrokLaunchArgs.ReasoningEffortForModel(agent.ModelLevel, agent.ModelId),
                ]);
            }

            // Kind-explicit, not `!isGrok && !isCodex`: OpenCode/Raw must not inherit `--effort`.
            if (isClaudeCode)
            {
                extraArgs.AddRange([
                    ClaudeLaunchArgs.EffortFlag,
                    ClaudeLaunchArgs.Effort(agent.ModelLevel),
                ]);
            }

            var composed = InstructionBundleComposer.Compose(
                attachedKeys,
                AgentReplyStyles.ComposedKey(agent.ReplyStyle),
                agent.SystemPromptAppend);
            composedStamp = composed.StampLine;
            if (!composed.IsEmpty)
            {
                var boundChannels = await _db.ChatChannels
                    .Where(c => c.AgentId == agent.Id && c.Enabled)
                    .Select(c => new { c.Provider, c.Title, c.ExternalId })
                    .ToListAsync(ct);
                var rendered = ChannelPreamble.Render(
                    composed.Text,
                    agent.Name,
                    boundChannels.Select(c => (c.Provider, c.Title ?? c.ExternalId)).ToList());
                if (isGrok)
                    rulesPayload = new(rendered, GrokRulesTransport.Version, Guid.NewGuid());
                else
                {
                    InstructionBundleComposer.EnsureWithinCommandLineBudget(
                        composed with { Text = rendered }, extraArgs, _delegationSettings.CommandLineBudgetChars, $"Agent '{agent.Name}'");
                    extraArgs.AddRange(integration?.InstructionArgs(rendered)
                        ?? new[] { "--append-system-prompt", rendered });
                }
            }
        }

        var instructionFileStamp = InstructionFileStamps
            .Compute(agent.WorkingDirectory, _policyRefresh.InstructionFiles ?? PolicyRefreshSettings.DefaultInstructionFiles)
            .StampLine;
        return new AgentLaunchComposition(
            extraEnv, extraArgs, delegationTokenHash, composedStamp, instructionFileStamp,
            rulesPayload, _delegationSettings.CommandLineBudgetChars, instructionsVersion);
    }

    public async Task<AgentKind?> PeekProfileKindAsync(Agent agent, CancellationToken ct)
    {
        if (StandingSpecialistSeatPolicy.IsAlternate(agent))
            return agent.Kind;
        if (agent.TuiProfileId is { } profileId)
        {
            return await _db.AgentTuiProfiles.AsNoTracking()
                .Where(profile => profile.Id == profileId)
                .Select(profile => (AgentKind?)profile.Kind)
                .FirstOrDefaultAsync(ct);
        }

        if (_launchResolver is not null)
        {
            var defaultProfileKind = await _db.AgentTuiProfiles.AsNoTracking()
                .Where(profile => profile.IsDefault)
                .Select(profile => (AgentKind?)profile.Kind)
                .FirstOrDefaultAsync(ct);
            if (defaultProfileKind is not null)
                return defaultProfileKind;
        }

        return Enum.TryParse<AgentKind>(
            _agentRegistry.LookupByName(_agentRegistry.Settings.DefaultDefinition).Kind,
            ignoreCase: true,
            out var legacyKind)
            ? legacyKind
            : null;
    }
}

public sealed record AgentLaunchComposition(
    IReadOnlyDictionary<string, string> ExtraEnv,
    IReadOnlyList<string> ExtraArgs,
    string DelegationTokenHash,
    string? ComposedStamp,
    string? InstructionFileStamp = null,
    GrokRulesPayload? GrokRulesPayload = null,
    int? CommandLineBudgetChars = null,
    string? OrchestratorInstructionsVersion = null);
