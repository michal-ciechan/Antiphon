using System.Security.Cryptography;
using System.Text;
using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Tests;

/// <summary>
/// CARD-0114: a reversible stand-in for the API key protector, so the importer tests can read back the global keys
/// it writes. The real protector has its own tests.
/// </summary>
internal sealed class ReversibleApiKeyProtector : IApiKeyProtector
{
    public string Protect(Guid keyId, string plaintext) =>
        $"{keyId:N}:{Convert.ToBase64String(Encoding.UTF8.GetBytes(plaintext))}";

    public string Unprotect(Guid keyId, string protectedValue)
    {
        var prefix = $"{keyId:N}:";
        if (!protectedValue.StartsWith(prefix, StringComparison.Ordinal))
            throw new CryptographicException("API key payload is invalid.");
        return Encoding.UTF8.GetString(Convert.FromBase64String(protectedValue[prefix.Length..]));
    }
}
