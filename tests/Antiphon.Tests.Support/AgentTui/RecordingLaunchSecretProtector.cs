using System.Security.Cryptography;
using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Tests.AgentTui;

public sealed class RecordingLaunchSecretProtector : IAgentTuiSecretProtector
{
    private int _unprotectCalls;
    public int UnprotectCalls => Volatile.Read(ref _unprotectCalls);

    public string Protect(Guid profileId, string environmentName, string plaintext) =>
        $"cipher:{profileId:N}:{environmentName}:{plaintext}";

    public string Unprotect(Guid profileId, string environmentName, string protectedValue)
    {
        Interlocked.Increment(ref _unprotectCalls);
        var prefix = $"cipher:{profileId:N}:{environmentName}:";
        if (!protectedValue.StartsWith(prefix, StringComparison.Ordinal))
            throw new CryptographicException("Purpose mismatch.");
        return protectedValue[prefix.Length..];
    }
}
