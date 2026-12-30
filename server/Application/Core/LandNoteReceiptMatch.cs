using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Core;

public static class LandNoteReceiptMatch
{
    public static bool IsReceipt(string expected, string promptText)
    {
        // Older Claude transcripts can still contain the envelope. Keep the scan and its evidence intact.
        var recorded = ClaudePaste.Unwrap(promptText, expected);
        return PromptSubmissionMatch.IsConfirmedBy(expected, recorded)
            && PromptSubmissionMatch.IsCompleteIn(expected, recorded);
    }
}
