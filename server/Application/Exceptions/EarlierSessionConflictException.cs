namespace Antiphon.Server.Application.Exceptions;

/// <summary>
/// CARD-2787: nothing was started, because an earlier process of the agent may still work on another runner. It says
/// nothing about the conversation to resume, so automatic recovery waits and does not count a failed resume.
/// </summary>
public sealed class EarlierSessionConflictException(string message, string code) : ConflictException(message, code);
