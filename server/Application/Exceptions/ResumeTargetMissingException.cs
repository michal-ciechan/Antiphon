namespace Antiphon.Server.Application.Exceptions;

/// <summary>
/// Internal control-flow marker: a --resume launch failed because the conversation is gone (Claude
/// needle, or runner 409 herdr_grok_native_session_missing). Thrown by AgentSessionService; restart
/// classification reads it as continuity unavailable and Herdr supervision evidence as no evidence.
/// It lives in Core so the Herdr project can classify it without referencing the server.
/// </summary>
internal sealed class ResumeTargetMissingException : Exception
{
    /// <summary>The operator-facing failure reason for a missing Claude resume target.</summary>
    internal const string ClaudeSessionNotFound =
        "Claude resume session was not found. Continue from last context in this worktree or start a new Claude session.";

    public ResumeTargetMissingException() : base(ClaudeSessionNotFound) { }

    public ResumeTargetMissingException(string detail) : base(detail) { }
}
