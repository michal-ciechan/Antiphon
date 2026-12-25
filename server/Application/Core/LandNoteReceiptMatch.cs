using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Core;

public static class LandNoteReceiptMatch
{
    public static bool IsReceipt(string expected, string promptText) =>
        PromptSubmissionMatch.IsConfirmedBy(expected, promptText)
        && PromptSubmissionMatch.IsCompleteIn(expected, promptText);
}
