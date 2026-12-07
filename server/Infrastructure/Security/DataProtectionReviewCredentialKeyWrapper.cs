using System.Security.Cryptography;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Microsoft.AspNetCore.DataProtection;

namespace Antiphon.Server.Infrastructure.Security;

/// <summary>
/// GitHub #159: wraps stored LLM credentials' data keys with the app-wide Data Protection key ring, the same provider, ring and
/// readiness handshake as <see cref="DataProtectionApiKeyProtector"/> (only the purpose chain differs, keyed on the record id).
/// The ring rotates its own keys; older keys keep unwrapping, and <c>POST /api/admin/credentials/rewrap</c> re-wraps every data key
/// under the ring's current key. Back the key ring up with the database (#84): without it no stored credential can be decrypted.
/// </summary>
public sealed class DataProtectionReviewCredentialKeyWrapper(IDataProtectionProvider provider, DataProtectionKeyRingReadiness readiness)
    : IReviewCredentialKeyWrapper
{
    private const string NotReadyMessage = "LLM credential key protection is not ready.";
    private const string InvalidPayloadMessage = "LLM credential data key payload is invalid.";

    public string Name => ReviewCredentialStoreSettings.DataProtectionWrapper;

    public string Wrap(Guid credentialId, byte[] dataKey)
    {
        if (!readiness.RevalidateAndObserveBeforeOperation())
            throw new CryptographicException(NotReadyMessage);
        var wrapped = For(credentialId).Protect(Convert.ToBase64String(dataKey));
        if (!readiness.RevalidateAndObserveAfterOperation(DataProtectionPayload.GetKeyId(wrapped, InvalidPayloadMessage)))
            throw new CryptographicException(NotReadyMessage);
        return wrapped;
    }

    public byte[] Unwrap(Guid credentialId, string wrapped)
    {
        var ringKeyId = DataProtectionPayload.GetKeyId(wrapped, InvalidPayloadMessage);
        if (!readiness.RevalidateAndObserveBeforeOperation(ringKeyId))
            throw new CryptographicException(NotReadyMessage);
        var dataKey = Convert.FromBase64String(For(credentialId).Unprotect(wrapped));
        if (!readiness.RevalidateAndObserveAfterOperation(ringKeyId))
            throw new CryptographicException(NotReadyMessage);
        return dataKey;
    }

    private IDataProtector For(Guid credentialId)
    {
        if (credentialId == Guid.Empty)
            throw new CryptographicException("LLM credential key protection requires a persisted credential id.");
        return provider.CreateProtector("Antiphon", "LlmCredentialDataKey", credentialId.ToString("D"));
    }
}
