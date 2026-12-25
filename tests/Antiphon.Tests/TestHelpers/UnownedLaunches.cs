using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Tests.TestHelpers;

/// <summary>No launch in this process owns anything: the lane starts its child directly.</summary>
internal sealed class UnownedLaunches : ILaunchOwnership
{
    public bool Owns(Guid sessionId) => false;
    public void ResumeInterrupted(Guid sessionId, Guid agentId) { }
    public bool TryRegister(Guid sessionId) => true;
    public void Unregister(Guid sessionId) { }
}
