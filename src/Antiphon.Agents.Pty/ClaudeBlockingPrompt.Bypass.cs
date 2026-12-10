namespace Antiphon.Agents.Pty;

public static partial class ClaudeBlockingPromptDetector
{
    /// <summary>CARD-2402 D-4: which Bypass Permissions option carries the highlight marker.</summary>
    public static ClaudeTrustDialogHighlight ReadBypassHighlight(string screen) => ClaudeTrustDialogHighlight.Unknown;
}
