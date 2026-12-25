namespace Antiphon.Server.Infrastructure.Agents.SessionRunner;

public sealed record PhoneHomeActiveObserver(int Worker, Guid SessionId, string EventName, string Phase, double ElapsedMs);
