using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Maps the generic <see cref="AgentModelLevel"/> to a provider's model-family ALIAS for launch
/// args. One method per agent kind, plus <see cref="For"/> which picks between them for a caller
/// that holds an <see cref="AgentKind"/>.
///
/// <para>Claude and Grok ride family ALIASES — never versioned model ids — so every launch picks up
/// the family's current model as known by the installed CLI (on 2026-09-27, Claude Code 2.1.280's
/// <c>opus</c> alias resolved to <c>claude-opus-5-5</c>; an older CLI can still resolve Opus 5.
/// Likewise Claude Code 2.1.284+ resolves <c>sonnet</c> to <c>claude-sonnet-5-5</c>, measured
/// 2026-09-29; 2.1.280-2.1.283 still resolve it to <c>claude-sonnet-5</c>. Claude Code 2.1.354+
/// resolves <c>opus</c> to <c>claude-opus-5-6</c> and <c>sonnet</c> to <c>claude-sonnet-5-6</c>,
/// measured 2026-12-22; <c>haiku</c> and <c>fable</c> are unchanged).
/// A kind whose integration owns its ladder answers first through
/// <see cref="Interfaces.IAgentKindIntegration.LevelModel"/>: Codex's ladder is
/// <c>CodexModelLadder</c>, which pins full slugs because Codex has no unversioned aliases, and
/// carries the CLI floors (docs/agent-kinds.md "Codex boundary"). These helpers are static, so they
/// read <see cref="AgentKindIntegrations.Default"/>.</para>
/// </summary>
public static class ModelLevelAliases
{
    /// <summary>
    /// The CLI floor of the model a launch actually runs, including exact profile pins; null for a
    /// kind whose integration names no floor (<see cref="Interfaces.IAgentKindIntegration.MinimumCliVersionForModel"/>).
    /// </summary>
    public static CodexCliVersion? MinimumCodexCliVersion(AgentKind kind, string? actualModel) =>
        AgentKindIntegrations.Default.For(kind).MinimumCliVersionForModel(actualModel);

    public static string ForClaude(AgentModelLevel level) => level switch
    {
        AgentModelLevel.Frontier => "fable",
        AgentModelLevel.High => "opus",
        AgentModelLevel.Medium => "sonnet",
        AgentModelLevel.Low => "haiku",
        _ => "opus",
    };

    // CARD-0169 collapsed every level onto one Grok id; 2026-09-21 operator instruction
    // bumped that pin from grok-4.6 to grok-4.7. grok-4.6 and grok-4.5 stay valid,
    // selectable model ids elsewhere (the AgentTuiRunnerCatalog listing, historical
    // records) — this only removes them from the level ladder new dispatches resolve through.
    public static string ForGrok(AgentModelLevel level) => "grok-4.7";

    /// <summary>
    /// The alias for the program a task or session ACTUALLY runs on (CARD-0084 S4). Every place that
    /// NAMES a tier to a human or to an interpreter — task events, retry/escalation texts, the check
    /// digest, the completion note's header, the handoff block — goes through this rather than
    /// <see cref="ForClaude"/>, or a Grok delegate's own events tell it it is running on <c>fable</c>.
    /// That is not a cosmetic slip: the escalation text is read as a promise about which model the
    /// next attempt gets, and the check digest is the evidence an interpreter reasons over.
    ///
    /// <para>Anything with no arm here and no integration ladder takes the Claude ladder, which keeps
    /// every pre-CARD-0084 string byte-identical. That fallback is safe only while
    /// <c>AgentTaskService.DelegatableKinds</c> admits exactly the kinds that DO have a ladder; a
    /// fourth delegatable kind must add its ladder (an arm here or its integration's
    /// <see cref="Interfaces.IAgentKindIntegration.LevelModel"/>) at the same time, or its tasks will
    /// silently read as Claude. Codex is the case that proves the contract is real rather than
    /// decorative (CARD-0099 S3): it was admitted and given its ladder in one commit. Launch arguments
    /// deliberately do NOT come through here — use <see cref="ForLaunch"/>, whose null arm prevents an
    /// unsupported runner kind from receiving a wrong process argument.</para>
    /// </summary>
    public static string For(AgentKind kind, AgentModelLevel level) =>
        AgentKindIntegrations.Default.For(kind).LevelModel(level) ?? kind switch
        {
            AgentKind.Grok => ForGrok(level),
            _ => ForClaude(level),
        };

    /// <summary>
    /// Maps a level for a process launch. Unlike <see cref="For"/>, this has no Claude fallback:
    /// display and interpreter text can preserve historical wording, but an unsupported runner kind
    /// must not receive a Claude model argument (CARD-0193).
    /// </summary>
    public static string? ForLaunch(AgentKind kind, AgentModelLevel level) =>
        AgentKindIntegrations.Default.For(kind).LevelModel(level) ?? kind switch
        {
            AgentKind.Grok => ForGrok(level),
            AgentKind.ClaudeCode => ForClaude(level),
            _ => null,
        };
}
