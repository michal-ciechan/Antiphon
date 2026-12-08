namespace Antiphon.Server.Application.Interfaces;

/// <summary>GitHub #183: one prompt about an ask (a <c>/explain</c> or free text), with the ask's context.</summary>
public sealed record AskPrompt(
    Guid AskId,
    string Kind,
    string SubjectKind,
    string SubjectId,
    string? SubjectLink,
    string Title,
    string Body,
    IReadOnlyDictionary<string, string?> Data,
    string Author,
    string Text,
    IReadOnlyList<string> Thread);

/// <summary>
/// What became of a prompt: <see cref="Reply"/> answered now (it goes into the thread), <see cref="DeliveredTo"/> handed to an
/// agent session that replies later through <c>POST /api/asks/{id}/reply</c>, or <see cref="Waiting"/> (no agent can take it
/// yet; it stays pending and is tried again) / <see cref="Unavailable"/> (it never will; the reason goes into the thread).
/// </summary>
public sealed record AskPromptOutcome(string? Reply, string? ReplyAuthor, Guid? DeliveredTo, bool Waiting, string? Unavailable)
{
    public static AskPromptOutcome Answered(string reply, string author) => new(reply, author, null, false, null);

    public static AskPromptOutcome Delivered(Guid session) => new(null, null, session, false, null);

    public static AskPromptOutcome Wait() => new(null, null, null, true, null);

    public static AskPromptOutcome Refused(string reason) => new(null, null, null, false, reason);
}

/// <summary>
/// GitHub #183: hands <c>/explain</c> and free-text prompts to the agent with the subject's context: the review run's helper (a
/// completion chain over the gate's context) for a gate, the card's agent session (through the session queue) for a card
/// question, the asking session for an agent's question.
/// </summary>
public interface IAskAgent
{
    Task<AskPromptOutcome> SubmitAsync(AskPrompt prompt, CancellationToken ct);
}
