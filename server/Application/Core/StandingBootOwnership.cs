namespace Antiphon.Server.Application.Services;

/// <summary>The open task that owns a session, if any (CARD-1156 D-3 item 4).</summary>
internal enum StandingBootTaskOwner
{
    None = 0,
    Queued = 1,
    Dispatched = 2,
    Working = 3,
    Blocked = 4,
}

/// <summary>An agent whose persistent pointer names the session.</summary>
internal sealed record StandingBootOwner(Guid AgentId, bool AlwaysOn);
