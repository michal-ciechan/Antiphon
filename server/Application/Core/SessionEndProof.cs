using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-2787. A runner that releases a process also forgets its exit code, so a properly stopped conversation can
/// have neither code nor signal. Its row then says in <see cref="AgentSession.FailureReason"/> that the end is
/// confirmed: the incidents of the stop are pruned, and the runner can leave the configuration. A resume clears it.
/// Only standing conversations on a remote runner carry it; the texts of delegates and cards stay as they are.
/// </summary>
internal static class SessionEndProof
{
    /// <summary>As good as an exit code: the runner is not asked about this conversation again.</summary>
    public const string Runner = "The session runner confirmed that this process is gone.";
    /// <summary>Settles a runner that does not answer. One that does is still asked.</summary>
    public const string Operator = "An operator recorded that this process is gone.";

    internal const int MaxLength = 2000;

    public static void Record(AgentSession session, string proof)
    {
        if (session is { StandingAgentId: not null, RunnerId.Length: > 0, Status: SessionStatus.Stopped or SessionStatus.Failed }
            && session.FailureReason?.EndsWith(proof, StringComparison.Ordinal) != true)
            session.FailureReason = session.FailureReason is { Length: > 0 } reason
                ? ColumnText.Clip(reason, MaxLength - proof.Length - 1) + " " + proof : proof;
    }
}
