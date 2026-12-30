namespace Antiphon.Server.Application.Exceptions;

/// <summary>
/// CARD-2882: a paged issue list stopped before GitHub said it was finished. The pages already read are not
/// the whole list, so an issue that is missing from them is not evidence that the issue is gone.
/// </summary>
public sealed class IssueListIncompleteException(string message, Exception? innerException = null)
    : Exception(message, innerException);
