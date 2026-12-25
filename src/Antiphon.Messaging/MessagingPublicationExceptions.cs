namespace Antiphon.Messaging;

/// <summary>The producer queue definitely refused a message before accepting it.</summary>
public sealed class MessagingQueueFullException(string message, Exception? innerException = null)
    : Exception(message, innerException);

/// <summary>The broker size limit definitely refused a message.</summary>
public sealed class MessagingMessageTooLargeException(string message, Exception? innerException = null)
    : Exception(message, innerException);
