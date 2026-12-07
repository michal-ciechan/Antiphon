namespace Antiphon.Server.Application.Services;

/// <summary>
/// Resolves the error string on an API-error stub (CARD-0401). Claude stamps it on the sibling
/// <c>AssistantText</c> that shares the TurnEnd's uuid; Codex stamps it on the TurnEnd itself.
/// The same-uuid read lives with each caller's store (<c>IChannelReplyStore</c>, the API error recovery store).
/// </summary>
internal static class ApiErrorStubText
{
    public static string? Prefer(string? assistantText, string? turnEndText)
    {
        if (!string.IsNullOrWhiteSpace(assistantText))
            return assistantText.Trim();
        return string.IsNullOrWhiteSpace(turnEndText) ? null : turnEndText.Trim();
    }
}
