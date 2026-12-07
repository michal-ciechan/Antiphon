using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Settings;

namespace Antiphon.Server.Infrastructure.Security;

/// <summary>
/// CARD-0653/CARD-0658: the one comparison every operator surface uses. The request must carry
/// <see cref="OperatorTokenFile.Header"/> matching the file's value. The client address is never
/// consulted: the public vhost reaches Kestrel through Caddy and Vite as a loopback connection.
/// </summary>
public static class OperatorCredential
{
    public static bool HeaderMatches(HttpContext http, PhoneHomeRunnerSettings settings)
        => HeaderMatches(http, settings, readExistingOnly: false);

    internal static bool HeaderMatches(HttpContext http, PhoneHomeRunnerSettings settings, bool readExistingOnly)
    {
        var provided = http.Request.Headers[OperatorTokenFile.Header].ToString();
        if (readExistingOnly && string.IsNullOrEmpty(provided))
            return false;

        var path = OperatorTokenFile.ResolvePath(settings.OperatorTokenPath);
        var expected = readExistingOnly ? OperatorTokenFile.ReadExisting(path) : OperatorTokenFile.ReadOrCreate(path);
        return expected is not null && OperatorTokenFile.Matches(expected, provided);
    }

    public static void Require(HttpContext http, PhoneHomeRunnerSettings settings, string message, bool readExistingOnly = false)
    {
        if (!HeaderMatches(http, settings, readExistingOnly))
            throw new ForbiddenException(message, "operator_token_required");
    }
}
