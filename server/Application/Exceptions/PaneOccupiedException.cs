namespace Antiphon.Server.Application.Exceptions;

/// <summary>
/// CARD-2790: nothing was started, because another process holds the tab that the agent names. It says nothing about the
/// conversation to resume, so automatic recovery waits and does not count a failed resume.
/// </summary>
public sealed class PaneOccupiedException(string message, string code) : ConflictException(message, code);
