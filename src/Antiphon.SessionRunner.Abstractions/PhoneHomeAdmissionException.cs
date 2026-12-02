namespace Antiphon.SessionRunner;

/// <summary>
/// An admission refusal with a problem code and HTTP status. Moved verbatim out of
/// <c>PhoneHomeCommandDispatcher.cs</c> (Herdr extraction slice 8): the Herdr attach path throws it too.
/// </summary>
public sealed class PhoneHomeAdmissionException(string code, string message, int statusCode) : Exception(message)
{
    public string Code { get; } = code;
    public int StatusCode { get; } = statusCode;
}
