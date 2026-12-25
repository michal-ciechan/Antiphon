using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Infrastructure.Agents.SessionRunner;

/// <summary>CARD-0824 S4a round 3 Review B-2: the caller's gate refused a request still waiting to be written; nothing was sent.</summary>
public sealed class PhoneHomeRequestRefusedException(PhoneHomeOperation operation, string reason)
    : Exception($"{operation} was not sent: {reason}")
{
    public string Reason { get; } = reason;
}
