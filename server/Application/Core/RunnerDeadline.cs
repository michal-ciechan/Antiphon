using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Services;

/// <summary>Use at a runner call only. HTTP deadlines look like cancellation. Phone-home has its own wire error.</summary>
public static class RunnerDeadline
{
    public static bool Expired(Exception error, CancellationToken caller) =>
        !caller.IsCancellationRequested && error is OperationCanceledException or TimeoutException
            or PhoneHomeTransportException { Code: PhoneHomeProblemTypes.RequestTimeout };
}
