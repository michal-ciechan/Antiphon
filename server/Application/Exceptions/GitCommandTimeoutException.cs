namespace Antiphon.Server.Application.Exceptions;

/// <summary>
/// A git child outlived its budget and was killed. It stays a <see cref="TimeoutException"/> for existing
/// callers, but it is never a database fault: dispatch admission fails the task instead of retrying storage.
/// </summary>
public sealed class GitCommandTimeoutException(string message) : TimeoutException(message);
