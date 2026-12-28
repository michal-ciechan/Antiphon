using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-2797: the answer to an immediate delivery that ended in a timeout or a lost connection, instead of a generic
/// 500. When a part of the message may have left, a second try could type it twice. When nothing left, a caller that
/// does not try again would lose it. Only the answer changes: the queue has already kept what it knows of the attempt.
/// </summary>
internal static class ImmediateDeliveryAnswer
{
    public const string UnknownCode = "input_delivery_unknown";
    public const string NotSentCode = "input_not_sent";
    public const string TooLongCode = "input_too_long";

    public const string NoRow = "The message is not queued either. Send it again later.";
    public const string HasRow = "The message is still in the session's queue, so do not add it a second time.";
    public const string MayHaveRow = "Send the message again later, unless the session's queue shows it.";

    /// <summary>CARD-2821: a message without a row that was held before the typing is gone, so its caller must hear it.</summary>
    public static SessionQueueDto RequireTyped(SessionQueueDto queue) =>
        queue is { ModalBlocked: true, LastDelivery: null }
            ? throw new ServiceUnavailableException(
                $"Nothing was sent. {Sentence(queue.ModalBlockedReason)}. {NoRow}", NotSentCode)
            : queue;

    private static string Sentence(string? reason) => reason switch
    {
        ConditionalInputOutcomes.ModalBlocked or "terminal-overlay" => "A dialog or a question is open in the session",
        ConditionalInputOutcomes.ObservationUnknown or null => "The screen of the session could not be read",
        ConditionalInputOutcomes.StaleObservation => "The screen of the session changed at that moment",
        _ => reason,
    };

    /// <param name="notSent">What becomes of a message of which nothing was sent.</param>
    /// <param name="unknown">What else is known of a message that may have been sent.</param>
    /// <param name="escapeIsMessage">The caller sends keys, so an Esc can be all of its message.</param>
    public static async Task<T> ForAsync<T>(
        string notSent, Func<Task<T>> deliver, string unknown = "", bool escapeIsMessage = false)
    {
        var trace = InputWriteTrace.Begin(escapeIsMessage);
        try
        {
            return await deliver();
        }
        catch (Exception ex) when (InputDeliveryUncertainException.Is(ex) || PhoneHomeTransportLoss.IsBeforeSend(ex)
            || PhoneHomeTransportLoss.IsTooLargeToSend(ex))
        {
            if (!trace.MayHaveLeft && PhoneHomeTransportLoss.IsTooLargeToSend(ex))
                throw new ContentTooLargeException(
                    "The message is too long for the connection to the runner of the session. Nothing was sent, and sending "
                    + "it again does not help. If the session's queue shows it, remove it there." + unknown, TooLongCode, ex);
            if (!trace.MayHaveLeft && ex is not InputDeliveryUncertainException)
                throw new ServiceUnavailableException(
                    "Nothing was sent. The runner of the session could not be reached. " + notSent, NotSentCode, ex);
            if (ex is InputDeliveryUncertainException { Known: { } known })
                throw new ConflictException($"{known}. Do not send it again.", ex, UnknownCode);
            throw new ConflictException(
                "The message may already have reached the session, but nothing confirms it yet. "
                + "Do not send it again. Check the session first." + unknown, ex, UnknownCode);
        }
    }
}
