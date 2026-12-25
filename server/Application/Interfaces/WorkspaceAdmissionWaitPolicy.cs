namespace Antiphon.Server.Application.Interfaces;

/// <summary>How long workspace admission may wait for a PostgreSQL lock.</summary>
public enum WorkspaceAdmissionWaitPolicy
{
    Background,
    // Used at an HTTP boundary that can expose a safe retry.
    Interactive,
    // An exhausted settlement budget can check admission once without waiting for the lock.
    Immediate,
}
