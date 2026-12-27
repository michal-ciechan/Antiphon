using Antiphon.Server.Application.Exceptions;

namespace Antiphon.Server.Api.Endpoints;

/// <summary>
/// CARD-2797: the answer to an immediate delivery that ended without anybody knowing whether the message was submitted.
/// A second try could type it twice, so the caller must hear that instead of a generic 500. Only the answer changes: the
/// queue has already kept what it knows of the attempt.
/// </summary>
internal static class ImmediateDeliveryAnswer
{
    public const string UnknownCode = "input_delivery_unknown";

    public static async Task<T> OrUnknownAsync<T>(this Task<T> delivery)
    {
        try
        {
            return await delivery;
        }
        catch (Exception ex) when (InputDeliveryUncertainException.Is(ex))
        {
            throw new ConflictException(
                "The message may already have reached the session, but nothing confirms it yet. "
                + "Do not send it again. Check the session first.", ex, UnknownCode);
        }
    }
}
