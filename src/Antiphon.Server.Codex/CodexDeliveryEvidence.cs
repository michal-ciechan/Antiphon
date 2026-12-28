using Antiphon.Agents.Pty;
using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Codex's delivery evidence (group F, docs/agent-kinds.md "Codex boundary"): the screen facts
/// <c>SessionMessageQueueService</c> used to read directly. A delegation task-brief pointer is
/// delivered as a pointer (<see cref="CodexPointerComposerEvidence"/>); submit is judged from the
/// composer frame; <see cref="CodexWorkingIndicator"/> is an immediate positive; and
/// <see cref="CodexMcpBoot"/> adds the boot-wedge clause. No behaviour change.
/// </summary>
public sealed class CodexDeliveryEvidence : IAgentKindDeliveryEvidence
{
    /// <summary>The boot-wedge incident clause for a visible MCP boot line (without its leading "; ").</summary>
    public const string McpBootHint = "MCP boot line still visible";

    public static CodexDeliveryEvidence Instance { get; } = new();

    private CodexDeliveryEvidence() { }

    public bool UsesPointerDelivery => true;

    public bool CanAcceptCorrection(string screen) => CodexStartupScreen.HasEmptyComposer(screen);

    public bool ComposerHoldsText(string screen) =>
        CodexPointerComposerEvidence.HoldsText(screen) && !CanAcceptCorrection(screen);

    public bool ComposerShows(string screen, string body) => CodexPointerComposerEvidence.Shows(screen, body);

    public bool PointerComposerIsComplete(string screen, string body) =>
        CodexPointerComposerEvidence.IsComplete(screen, body);

    public int PointerComposerPrefixLength(string screen, string body) =>
        CodexPointerComposerEvidence.MatchingPrefixLength(screen, body);

    public bool JudgesSubmitFromComposer => true;

    public bool IsWorking(string screen) => CodexWorkingIndicator.IsVisible(screen);

    public string? BootWedgeHint(string screen) => CodexMcpBoot.IsVisible(screen) ? McpBootHint : null;
}
