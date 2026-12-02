using System.Globalization;
using System.Text.RegularExpressions;
using Antiphon.Agents.Pty;
using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Codex's subscription-usage panel (CARD-0141/CARD-0143; group H, docs/agent-kinds.md "Codex
/// boundary"), moved unchanged out of <c>SubscriptionUsageParser</c>: the buffer is cleaned with
/// <see cref="CodexOutputText.Clean"/> so cursor-separated words survive, and the panel reads
/// "Weekly limit: N% left" with an optional "resets HH:mm on d MMM".
/// </summary>
public static class CodexUsagePanel
{
    /// <summary>Codex: remaining. Measured CARD-0141 ("Weekly limit: 3% left").</summary>
    internal const bool PercentageIsRemaining = true;

    private static readonly Regex Remaining = new(
        @"Weekly\s+limit:\s*(?:\[[\u2588\u2591]{1,80}\]\s*)?(\d+(?:\.\d+)?)\s*%\s*left",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex Reset = new(
        @"resets\s+(\d{1,2}:\d{2}\s+on\s+\d{1,2}\s+[A-Za-z]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static string Clean(string? rawBuffer) => CodexOutputText.Clean(rawBuffer);

    /// <summary>The panel, or null when no parsable "% left" line is present.</summary>
    public static AgentUsagePanel? Read(string stripped)
    {
        var remainingMatch = Remaining.Match(stripped);
        if (!remainingMatch.Success
            || !double.TryParse(remainingMatch.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var percent))
        {
            return null;
        }

        string? resetsRaw = null;
        var resetMatch = Reset.Match(stripped);
        if (resetMatch.Success)
            resetsRaw = resetMatch.Groups[1].Value.Trim();

        return new AgentUsagePanel(percent, PercentageIsRemaining, PlanLabel: null, resetsRaw,
            remainingMatch, resetMatch.Success ? resetMatch : null);
    }
}
