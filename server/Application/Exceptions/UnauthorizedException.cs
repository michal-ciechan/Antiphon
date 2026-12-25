namespace Antiphon.Server.Application.Exceptions;

/// <summary>
/// Thrown when a request presents a credential that is missing, malformed, unknown, expired or revoked (GitHub #113:
/// a BYOA key). Maps to HTTP 401. The message never repeats the credential.
/// </summary>
public class UnauthorizedException : HttpException
{
    public UnauthorizedException(string message, string code)
        : base(401, message, code)
    {
    }
}
