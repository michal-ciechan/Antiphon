using Antiphon.Server.Application.Exceptions;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-0679 D-5/D-7: the failures that mean "no phone-home connection could carry this request",
/// as opposed to a runner that answered. A timeout is deliberately not one of them: a request that
/// timed out may have reached the runner and been acted on.
/// </summary>
public static class PhoneHomeTransportLoss
{
    /// <summary>The dispatch gate's refusal on a connection that is not (or no longer) eligible.</summary>
    public const string NotDispatchEligibleMessage = "Phone-home connection is not dispatch-eligible.";

    public static bool Is(Exception ex) =>
        ex is PhoneHomeTransportException
        {
            Code: PhoneHomeProblemTypes.ConnectionClosedBeforeSend or PhoneHomeProblemTypes.ConnectionClosedInFlight,
        }
        || ex is ServiceUnavailableException { Code: PhoneHomeProblemTypes.Unavailable }
        || ex is InvalidOperationException { Message: NotDispatchEligibleMessage };

    /// <summary>
    /// CARD-2618: the server's own phone-home admission gate refused the request before its frame
    /// was written. Kept apart from <see cref="Is"/>: no connection was lost, so there is no runner
    /// to wait for; the request never left, which makes a retry side-effect free. A runner's wire
    /// 429 is an answer (a <see cref="ConflictException"/>), never this.
    /// </summary>
    public static bool IsRequestRefusedBeforeSend(Exception ex) =>
        ex is PhoneHomeTransportException { Code: PhoneHomeProblemTypes.RequestLimit };

    /// <summary>
    /// CARD-2807: the connection gave this up before its frame was written, and a later try can succeed.
    /// </summary>
    public static bool IsBeforeSend(Exception ex) =>
        IsRequestRefusedBeforeSend(ex)
        || ex is PhoneHomeTransportException { Code: PhoneHomeProblemTypes.ConnectionClosedBeforeSend }
        || ex is InvalidOperationException { Message: NotDispatchEligibleMessage };

    /// <summary>
    /// CARD-2815: the frame is above the limit of the connection. Nothing of it was written, and no later try can
    /// succeed. A request never fails with this for its answer: one that is too large closes the connection.
    /// </summary>
    public static bool IsTooLargeToSend(Exception ex) =>
        ex is PhoneHomeTransportException { Code: PhoneHomeProblemTypes.MessageTooLarge };
}
