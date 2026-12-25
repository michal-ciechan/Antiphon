using Antiphon.Server.Domain.Enums;
using TUnit.Core.Exceptions;

namespace Antiphon.Tests.Agents;

/// <summary>
/// The <see cref="AgentKind"/> form of the real-CLI stub-proxy gate. It lives in its own file because
/// Antiphon.Herdr.Tests links RealCliStubGate.cs for the moved Herdr canaries (Herdr/Codex extraction slice 17b)
/// and does not reference the server, which owns <see cref="AgentKind"/>.
/// </summary>
internal static partial class RealCliStubGate
{
    public static void SkipIfNotEligible(AgentKind kind)
    {
        switch (kind)
        {
            case AgentKind.ClaudeCode:
                SkipIfNotEligibleClaude();
                break;
            case AgentKind.Grok:
                SkipIfNotEligibleGrok();
                break;
            case AgentKind.Codex:
                SkipIfNotEligibleCodex();
                break;
            default:
                RequireWindowsAndOptIn();
                throw new SkipTestException($"No real-CLI stub-proxy canary for kind {kind}");
        }
    }
}
