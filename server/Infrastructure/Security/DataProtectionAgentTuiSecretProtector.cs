using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Infrastructure.Security;

namespace Antiphon.Server.Infrastructure.Agents.Tui;

/// <summary>
/// The agent TUI profile secret store (scheduled for removal in the next major, with
/// <c>AgentTuiSecretMigrator</c>). It encrypts with the app-wide data protection key ring that
/// <see cref="DataProtectionKeyRingSetup"/> configures and shares with the API key store.
/// </summary>
public sealed class DataProtectionAgentTuiSecretProtector : IAgentTuiSecretProtector
{
    private readonly IDataProtectionProvider _provider;
    private readonly DataProtectionKeyRingReadiness _readiness;

    public DataProtectionAgentTuiSecretProtector(
        IDataProtectionProvider provider,
        DataProtectionKeyRingReadiness readiness)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _readiness = readiness ?? throw new ArgumentNullException(nameof(readiness));
    }

    public string Protect(Guid profileId, string environmentName, string plaintext)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        var protectedValue = For(profileId, environmentName).Protect(plaintext);
        EnsureReadyAfterOperation(GetPayloadKeyId(protectedValue));
        return protectedValue;
    }

    public string Unprotect(Guid profileId, string environmentName, string protectedValue)
    {
        ArgumentNullException.ThrowIfNull(protectedValue);
        var keyId = GetPayloadKeyId(protectedValue);
        var plaintext = For(profileId, environmentName, keyId).Unprotect(protectedValue);
        EnsureReadyAfterOperation(keyId);
        return plaintext;
    }

    private IDataProtector For(
        Guid profileId,
        string environmentName,
        Guid? requiredKeyId = null)
    {
        var isReady = requiredKeyId.HasValue
            ? _readiness.RevalidateAndObserveBeforeOperation(requiredKeyId.Value)
            : _readiness.RevalidateAndObserveBeforeOperation();
        if (!isReady)
        {
            throw new CryptographicException(
                "Agent TUI managed-secret protection is not ready.");
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(environmentName);
        return _provider.CreateProtector(
            "Antiphon",
            "AgentTui",
            "ProfileSecret",
            profileId.ToString("D"),
            environmentName);
    }

    private void EnsureReadyAfterOperation(Guid requiredKeyId)
    {
        if (!_readiness.RevalidateAndObserveAfterOperation(requiredKeyId))
        {
            throw new CryptographicException(
                "Agent TUI managed-secret protection is not ready.");
        }
    }

    private static Guid GetPayloadKeyId(string protectedValue) =>
        DataProtectionPayload.GetKeyId(
            protectedValue,
            "Agent TUI managed-secret payload is invalid.");
}
