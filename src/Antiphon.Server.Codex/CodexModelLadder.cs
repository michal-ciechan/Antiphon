using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Codex's model ladder and its CLI floors (CARD-0099 S3, CARD-0396, CARD-0611, CARD-0903), moved
/// unchanged from <c>ModelLevelAliases</c> in slice 11 of the Codex extraction and reached through
/// <c>CodexAgentKindIntegration</c> (docs/agent-kinds.md "Codex boundary").
///
/// <para><b>Codex cannot ride family aliases</b>: measured 2026-08-20 against codex-cli 0.147.0,
/// <c>-m luna</c> is rejected twice over — "Model metadata for `luna` not found" locally, then HTTP
/// 400 "the 'luna' model is not supported" from the service. There are no unversioned aliases in
/// Codex's catalog (bare <c>astra</c> 400s the same way), so the ladder pins full slugs
/// (<c>gpt-6.3-astra</c> / <c>gpt-6.2-sol</c> / <c>gpt-6.2-sol</c> / <c>gpt-5.6-luna</c>) and needs
/// deliberate catalog bumps. Both 6.2 models have floor 0.169.1; 6.3 Astra has floor 0.177.3. The explicit <c>gpt-6-astra</c>
/// alias has a documented floor of 0.153.4. <c>gpt-6.1-sol</c> keeps recorded floor 0.159.1.
/// CARD-0959 reports runner CLI observations independently of task admission. The runner can
/// refuse a cold GPT-6.2 launch when the selected launcher is verified below its floor.</para>
///
/// <para>The operator pinned Frontier to <c>gpt-6.2-astra</c> on 2026-11-21 and promoted it to
/// <c>gpt-6.3-astra</c> on 2026-12-15 (CARD-2437 follow-up); <c>gpt-6.2-astra</c> stays an explicit
/// delegatable alias. Low is
/// <c>gpt-5.6-luna</c>. The operator pinned both High and Medium to <c>gpt-6.2-sol</c> on
/// 2026-11-19. They use the same model but retain distinct reasoning efforts (high and medium).
/// <c>gpt-6-astra</c> is an explicit delegatable alias. The old <c>gpt-6.1-sol</c>,
/// <c>gpt-6-sol</c> and <c>gpt-5.6-terra</c> slugs remain selectable profile ids and recognizable
/// historical aliases.</para>
///
/// <para>Low → Medium and High → Frontier are real model changes. Medium → High and High → Medium
/// use <c>AgentTaskService.SameModelEscalationNote</c>'s same-alias fresh-context wording; the
/// former increases reasoning effort. The note compares aliases for every kind.</para>
///
/// <para>CARD-2437: <c>gpt-6.3-astra</c> has floor 0.177.3, the first linux-x64 binary whose bundled
/// catalog lists it. After explicit canaries succeeded on desktop and server2 (codex-cli 0.177.4) the
/// operator made it the Frontier rung (2026-12-15/16). A runner whose fresh, matching observation is
/// below that floor refuses a cold Frontier launch with <c>codex_cli_model_unsupported</c>.</para>
///
/// <para><c>gpt-6.2-sol</c> is bundled from codex-cli 0.169.1 onward and supports both medium and
/// high effort in 0.170.0. Its catalog default is still <c>low</c>. Do not pass bare <c>astra</c>
/// or <c>sol</c>, and do not pass <c>ultra</c>.</para>
/// </summary>
public static class CodexModelLadder
{
    /// <summary>One rung: the full model slug and the CLI floor that model needs, if any.</summary>
    public sealed record Entry(string ModelId, CodexCliVersion? MinimumCliVersion);

    private static readonly CodexCliVersion Codex62Floor = CodexCliVersion.Gpt62CatalogFloor;
    // Declared before Frontier: static initializers run in textual order.
    private static readonly CodexCliVersion Codex63AstraFloor = CodexCliVersion.Gpt63AstraCatalogFloor;
    private static readonly Entry Frontier = new(ModelAlias.Gpt63Astra, Codex63AstraFloor);
    private static readonly Entry Sol = new(ModelAlias.Gpt62Sol, Codex62Floor);
    private static readonly Entry Low = new(ModelAlias.Gpt56Luna, null);
    private static readonly CodexCliVersion Codex61SolFloor = CodexCliVersion.Parse("0.159.1")!;

    /// <summary>The rung for <paramref name="level"/>; any level other than Frontier and Low is Sol.</summary>
    public static Entry For(AgentModelLevel level) => level switch
    {
        AgentModelLevel.Frontier => Frontier,
        AgentModelLevel.Low => Low,
        _ => Sol,
    };

    /// <summary>The model slug for <paramref name="level"/>.</summary>
    public static string ModelFor(AgentModelLevel level) => For(level).ModelId;

    /// <summary>The floor belongs to the actual explicit model, including exact profile pins.</summary>
    public static CodexCliVersion? MinimumCliVersion(string? actualModel)
    {
        if (string.IsNullOrWhiteSpace(actualModel))
            return null;

        var model = actualModel.Trim();
        if (string.Equals(model, ModelAlias.Gpt62Sol, StringComparison.OrdinalIgnoreCase)
            || string.Equals(model, ModelAlias.Gpt62Astra, StringComparison.OrdinalIgnoreCase))
            return Codex62Floor;
        if (string.Equals(model, ModelAlias.Gpt63Astra, StringComparison.OrdinalIgnoreCase))
            return Codex63AstraFloor;
        if (string.Equals(model, ModelAlias.Gpt61Sol, StringComparison.OrdinalIgnoreCase))
            return Codex61SolFloor;
        return null;
    }
}
